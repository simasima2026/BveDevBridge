using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using BveDevBridge.AutoRun;
using BveTypes.ClassWrappers;

namespace BveDevBridge;

/// <summary>Commands that drive the train by themselves and record the run.</summary>
public sealed partial class PluginMain
{
	private AutoRunner autoRun;

	private string autoRunOwner;

	/// <summary>Commands that would pull the train away from under a run end it first, so that its record stays true.</summary>
	private static readonly HashSet<string> EndsAutoRun = new HashSet<string> { "goto", "speed", "reload", "open_scenario", "time" };

	/// <summary>Fields of every request that say nothing about the run.</summary>
	private static readonly HashSet<string> Envelope = new HashSet<string> { "owner", "protocol", "id", "command", "deadline_ms", "token" };

	private void AutoRunTick()
	{
		AutoRunner run = autoRun;
		if (run == null || !run.Running) return;
		try { run.Tick(); }
		catch (Exception ex) { run.Finish("error: " + ex.GetType().Name + ": " + ex.Message); }
	}

	private void AutoRunFrame()
	{
		try { autoRun?.OnFrame(); }
		catch (Exception ex) { autoRun?.Finish("error: " + ex.GetType().Name + ": " + ex.Message); }
	}

	/// <summary>Called from Poll, which goes on while BVE shows a message box.</summary>
	private void WatchAutoRun()
	{
		AutoRunner run = autoRun;
		if (run == null || !run.Running) return;
		try { run.Watch(() => Dialogs.Describe(dispatcher.Handle)); }
		catch (Exception ex) { run.Finish("error: " + ex.GetType().Name + ": " + ex.Message); }
		// A run can take two hours. Nobody sends commands meanwhile, so the run itself keeps the reservation of its owner alive.
		if (lease != null && lease.Active && lease.Owner == autoRunOwner && (lease.ExpiresUtc - DateTime.UtcNow).TotalSeconds < 120)
		{
			lease = new Lease(lease.Owner, lease.SinceUtc, DateTime.UtcNow.AddSeconds(300));
		}
	}

	private void EndAutoRunBefore(string command)
	{
		if (autoRun != null && autoRun.Running && EndsAutoRun.Contains(command)) autoRun.Finish("interrupted_by_" + command);
	}

	private bool AutoRunCommands(string command, Dictionary<string, object> arguments, Dictionary<string, object> response)
	{
		switch (command)
		{
		case "auto_run_start":
			StartAutoRun(arguments);
			response["run"] = autoRun.Status(1);
			break;
		case "auto_run_status":
			response["run"] = autoRun?.Status((int)Within(arguments, "events", 8, 0, 40));
			break;
		case "auto_run_stop":
			if (autoRun == null) throw new BridgeException("NOT_FOUND", "No run has been started");
			autoRun.Finish("command");
			response["summary"] = autoRun.Summary();
			break;
		case "auto_run_report":
			ReportAutoRun(arguments, response);
			break;
		default:
			return false;
		}
		if (Profiling.ProfileFiles.LastError != null) response["file_error"] = Profiling.ProfileFiles.LastError;
		response["ok"] = true;
		return true;
	}

	private void ReportAutoRun(Dictionary<string, object> arguments, Dictionary<string, object> response)
	{
		AutoRunner run = autoRun ?? throw new BridgeException("NOT_FOUND", "No run has been started");
		response["running"] = run.Running;
		switch (Get(arguments, "section") as string ?? "summary")
		{
		case "summary":
			response["summary"] = run.Summary();
			break;
		case "stations":
			response["stations"] = run.StationRows();
			break;
		case "events":
			response["events"] = run.EventRows((int)Within(arguments, "from", 0, 0, RunLog.MaxEvents), (int)Within(arguments, "count", 40, 1, 100), Get(arguments, "event") as string);
			break;
		case "samples":
			response["samples"] = run.SampleRows(Within(arguments, "from_m", 0, -1e7, 1e7), Within(arguments, "to_m", 1e7, -1e7, 1e7), (int)Within(arguments, "count", 40, 1, 100));
			break;
		default:
			throw new BridgeException("BAD_REQUEST", "section must be summary, stations, events or samples");
		}
	}

	private void StartAutoRun(Dictionary<string, object> arguments)
	{
		Scenario scenario = LoadedScenario();
		if (autoRun != null && autoRun.Running) throw new BridgeException("BUSY", "A run is already going on; stop it first");
		string modeText = Get(arguments, "mode") as string ?? "plan";
		if (!Enum.TryParse(modeText, true, out RunMode mode) || !Enum.IsDefined(typeof(RunMode), mode) || char.IsDigit(modeText[0]))
		{
			throw new BridgeException("BAD_REQUEST", "mode must be plan, record or replay");
		}
		var options = new RunOptions
		{
			Margin = Within(arguments, "margin_kmh", 3, 0, 30) / 3.6,
			Deceleration = Within(arguments, "deceleration_kmh_s", 1.6, 0.5, 5) / 3.6,
			ArriveEarly = (int)(Within(arguments, "arrive_early_s", 5, 0, 120) * 1000),
			FollowAtc = Choice(arguments, "atc", "follow", "ahead") == "follow",
			Punctual = !(Get(arguments, "on_time") is bool onTime) || onTime,
		};
		if (arguments.ContainsKey("max_speed_kmh")) options.MaxSpeed = Within(arguments, "max_speed_kmh", 0, 5, 500) / 3.6;
		var air = new AirBrakeSetting { Forget = Choice(arguments, "air_brake", "keep", "auto") == "auto" };
		if (arguments.ContainsKey("air_brake_below_kmh")) air.Below = Within(arguments, "air_brake_below_kmh", 0, 0, 60) / 3.6;
		if (arguments.ContainsKey("air_brake_fill_s")) air.Fill = Within(arguments, "air_brake_fill_s", 5, 0.1, 15);
		bool fast = Get(arguments, "fast_forward") is bool f && f;
		int? panel = arguments.ContainsKey("atc_speed_panel") ? (int)Within(arguments, "atc_speed_panel", 0, 0, 1023) : (int?)null;
		NotchTape replay = mode == RunMode.Replay ? ReadTape(Get(arguments, "notches") as string) : null;

		VehicleLocation here = scenario.VehicleLocation;
		int? untilStation = null;
		double? untilLocation = null;
		if (arguments.ContainsKey("until_station"))
		{
			Dictionary<string, object> station = MapQueries.FindStation(scenario.Map, arguments["until_station"]);
			double at = Convert.ToDouble(station["location_m"]);
			if (at <= here.Location) throw new BridgeException("OUT_OF_RANGE", station["name"] + " is not ahead of the train");
			if ((bool)station["pass"]) untilLocation = at; else untilStation = (int)station["index"];
		}
		if (arguments.ContainsKey("until_m"))
		{
			untilLocation = Number(arguments, "until_m");
			if (untilLocation <= here.Location) throw new BridgeException("OUT_OF_RANGE", "until_m is not ahead of the train");
		}

		TimeManager time = scenario.TimeManager;
		if (time.State != TimeManager.GameState.Forward) time.State = TimeManager.GameState.Forward;
		Profiling.ProfileFiles.LastError = null;
		string vehicle = null;
		try { vehicle = BveHacker.MainForm.CurrentScenarioInfo?.VehicleFiles?.SelectedFile?.Path; }
		catch (Exception) { } // only means that nothing is remembered about this vehicle
		var settings = arguments.Where(a => !Envelope.Contains(a.Key)).ToDictionary(a => a.Key, a => a.Value);
		autoRun = new AutoRunner(BveHacker.BveTypes, scenario, BveHacker.InputManager, mode, options, fast, panel, replay,
			_ => (x, driver) => untilLocation.HasValue && x.Location >= untilLocation || untilStation.HasValue && driver.Phase == RunPhase.Waiting && driver.Target.Index == untilStation,
			vehicle, Get(arguments, "label") as string, settings, air);
		autoRunOwner = lease != null && lease.Active ? lease.Owner : null;
	}

	private static string Choice(Dictionary<string, object> arguments, string name, params string[] allowed)
	{
		object value = Get(arguments, name);
		if (value == null) return allowed[0];
		return allowed.Contains(value as string) ? (string)value : throw new BridgeException("BAD_REQUEST", name + " must be " + string.Join(" or ", allowed));
	}

	/// <summary>The notches of an earlier run: a file that the bridge wrote, or by default the run before this one.</summary>
	private NotchTape ReadTape(string path)
	{
		if (string.IsNullOrEmpty(path))
		{
			if (autoRun == null) throw new BridgeException("BAD_REQUEST", "Give notches, the path of a notches.csv; no run has been recorded since BVE was started");
			path = Path.Combine(autoRun.Folder, "notches.csv");
		}
		if (!Path.IsPathRooted(path) || path.StartsWith(@"\\", StringComparison.Ordinal) || !path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
		{
			throw new BridgeException("BAD_REQUEST", "notches must be the absolute path of a local .csv file");
		}
		try
		{
			using (var file = new StreamReader(path, Encoding.UTF8)) return NotchTape.Parse(file);
		}
		catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
		{
			throw new BridgeException("NOT_FOUND", "The notch file cannot be read: " + ex.Message);
		}
	}
}
