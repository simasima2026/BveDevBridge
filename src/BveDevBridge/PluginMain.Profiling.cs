using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using BveDevBridge.Profiling;
using BveTypes.ClassWrappers;

namespace BveDevBridge;

/// <summary>Commands of the rendering and memory profilers. Runs on BVE's UI thread like every other command.</summary>
public sealed partial class PluginMain
{
	private const int MaxRows = 50;

	private MemorySnapshots snapshots;

	private bool loadedSnapshotDue;

	private long closedAt;

	private void InitializeProfiling()
	{
		snapshots = new MemorySnapshots(stats);
		try { ModelFiles.Install(BveHacker.BveTypes.GetClassInfoOf<Model>().GetSourceMethodOf(nameof(Model.FromXFile)).Source); }
		catch (Exception ex) { Trace.WriteLine("BveDevBridge: model files are not recorded: " + ex.Message); }
		BveHacker.PreviewTick += OnPluginsBefore;
		BveHacker.PostTick += OnPluginsAfter;
		AutoSnapshot("bve_started");
	}

	private void DisposeProfiling()
	{
		BveHacker.PreviewTick -= OnPluginsBefore;
		BveHacker.PostTick -= OnPluginsAfter;
		if (RenderProfiler.Running) RenderProfiler.Stop("bve_closing");
	}

	private static void OnPluginsBefore(object sender, EventArgs e) => RenderProfiler.PluginsBefore();

	private static void OnPluginsAfter(object sender, EventArgs e) => RenderProfiler.PluginsAfter();

	private void AutoSnapshot(string label, Dictionary<string, object> load = null)
	{
		try
		{
			Dictionary<string, object> data = snapshots.Take(label, true, scenarioPath, scenarioGeneration, null, null);
			if (load != null) data["load"] = load;
		}
		catch (Exception ex) { Trace.WriteLine("BveDevBridge: no memory snapshot: " + ex.Message); }
	}

	private void ProfilingScenarioOpened()
	{
		if (RenderProfiler.Running) FinishProfile("scenario_changed");
		closedAt = 0;
		ModelFiles.ResetTotals();
		AutoSnapshot("before_load");
	}

	private void ProfilingScenarioClosed()
	{
		if (RenderProfiler.Running) FinishProfile("scenario_closed");
		loadedSnapshotDue = false;
		closedAt = Stopwatch.GetTimestamp();
		snapshots.Scenarios.Closed();
		AutoSnapshot("scenario_closing");
	}

	/// <summary>Called from Poll, never from inside a hook.</summary>
	private void WatchProfiling()
	{
		if (RenderProfiler.StopRequested) FinishProfile("limit");
		if (loadedSnapshotDue && !scenarioLoading && BveHacker.IsScenarioCreated)
		{
			loadedSnapshotDue = false;
			try { snapshots.Scenarios.Loaded(BveHacker.Scenario, scenarioPath, scenarioGeneration); }
			catch (Exception ex) { Trace.WriteLine("BveDevBridge: the scenario's objects are not watched: " + ex.Message); }
			AutoSnapshot(reloadSkipStructures ? "loaded_without_structures" : "loaded", ModelFiles.Totals());
		}
		if (closedAt != 0 && Stopwatch.GetTimestamp() - closedAt > 3 * Stopwatch.Frequency)
		{
			closedAt = 0;
			AutoSnapshot("scenario_closed_3s_ago");
		}
	}

	private Dictionary<string, object> profileFiles;

	private void FinishProfile(string reason)
	{
		try
		{
			ProfileResult result = RenderProfiler.Stop(reason);
			if (result != null) profileFiles = result.Export(result.Summary["label"] as string);
		}
		catch (Exception ex)
		{
			ProfileFiles.LastError = "The profile could not be evaluated: " + ex.GetType().Name + ": " + ex.Message;
		}
	}

	/// <summary>False when the command is not one of the profiler's.</summary>
	private bool ProfilingCommands(string command, Dictionary<string, object> arguments, Dictionary<string, object> response)
	{
		switch (command)
		{
		case "profile_start":
		{
			Scenario scenario = LoadedScenario();
			string detail = Get(arguments, "detail") as string ?? "frame";
			if (!Enum.TryParse(detail, true, out ProfileDetail level) || !Enum.IsDefined(typeof(ProfileDetail), level) || char.IsDigit(detail[0]))
			{
				throw new BridgeException("BAD_REQUEST", "detail must be frame, block or model");
			}
			int maxFrames = (int)Within(arguments, "max_frames", 3600, 10, 20000);
			double maxSeconds = Within(arguments, "max_seconds", 60, 0.5, 600);
			ProfileFiles.LastError = null;
			response["profile"] = RenderProfiler.Start(BveHacker.BveTypes, scenario, scenarioGeneration, level, ProfileFiles.SafeLabel(Get(arguments, "label") as string), maxFrames, maxSeconds);
			break;
		}
		case "profile_cut":
			response["profile"] = RenderProfiler.Cut();
			break;
		case "profile_stop":
			if (RenderProfiler.Running) FinishProfile("command");
			ReportProfile("summary", arguments, response);
			break;
		case "profile_report":
			ReportProfile(Get(arguments, "section") as string ?? "summary", arguments, response);
			break;
		case "resource_stats":
			ResourceStats(arguments, response);
			break;
		case "system_counters":
		{
			Dictionary<string, object> counters = SystemCounters.Last(Within(arguments, "max_age_s", 5, 0, 3600));
			if (counters == null) SystemCounters.Start((int)Within(arguments, "window_ms", 1000, 200, 10000));
			response["running"] = counters == null;
			response["counters"] = counters;
			break;
		}
		case "memory_snapshot":
		{
			ResourceInventory resources = null;
			if (Get(arguments, "resources") is bool wanted && wanted)
			{
				resources = ResourceInventory.Collect(BveHacker.BveTypes, LoadedScenario(), scenarioGeneration);
			}
			Dictionary<string, object> snapshot;
			try
			{
				snapshot = snapshots.Take(ProfileFiles.SafeLabel(Get(arguments, "label") as string), false, scenarioPath, scenarioGeneration, resources, SystemCounters.Last(15));
			}
			finally { resources?.ReleaseReferences(); }
			// Not asked either way: look when there is something to explain and the caller accepts a pause anyway.
			bool walk = Get(arguments, "objects") is bool objects ? objects : resources != null && ((System.Collections.ICollection)snapshot["closed_scenarios_still_in_memory"]).Count > 0;
			if (walk) snapshot["objects"] = WalkObjects();
			response["snapshot"] = snapshot;
			break;
		}
		case "memory_snapshots":
			response["snapshots"] = snapshots.List();
			break;
		case "memory_diff":
			response["diff"] = snapshots.Diff((int)Number(arguments, "from"), (int)Number(arguments, "to"));
			break;
		default:
			return false;
		}
		if (ProfileFiles.LastError != null) response["file_error"] = ProfileFiles.LastError;
		response["ok"] = true;
		return true;
	}

	/// <summary>What still refers to closed scenarios and which .NET types take the memory. BVE stands still meanwhile.</summary>
	private Dictionary<string, object> WalkObjects()
	{
		var walk = new ObjectWalk(TimeSpan.FromSeconds(10), knownName: type => !type.IsGenericType && BveHacker.BveTypes.TryGetWrapperTypeOf(type, out Type wrapper) ? "BVE." + wrapper.Name : null);
		snapshots.Scenarios.Describe(walk);
		walk.AddRoot("BveHacker", BveHacker);
		walk.AddRoot("Extensions", Extensions);
		walk.AddRoot("BveDevBridge", this);
		foreach (Form form in Application.OpenForms) walk.AddRoot("form " + form.Name, form);
		string[] known = { "BveEx", "BveTypes", "BveDevBridge", "ObjectiveHarmonyPatch", "TypeWrapping", "FastMember" };
		walk.AddStaticFields(AppDomain.CurrentDomain.GetAssemblies(), type => (type.Attributes & System.Reflection.TypeAttributes.BeforeFieldInit) != 0
			&& known.Contains(type.Assembly.GetName().Name.Split('.')[0]));
		return walk.Run();
	}

	/// <summary>Conditions outside the scenery that limit the frame rate.</summary>
	private Dictionary<string, object> DisplayState()
	{
		var d = new Dictionary<string, object>();
		try
		{
			d["foreground"] = GetForegroundWindow() == dispatcher.Handle;
			d["minimized"] = ((Form)dispatcher).WindowState == FormWindowState.Minimized;
			SlimDX.Direct3D9.PresentParameters present = Direct3DProvider.Instance?.PresentParameters;
			if (present != null)
			{
				d["windowed"] = present.Windowed;
				d["present_interval"] = present.PresentationInterval.ToString();
				d["back_buffer"] = present.BackBufferWidth + "x" + present.BackBufferHeight;
				d["multisample"] = present.Multisample.ToString();
			}
		}
		catch (Exception ex) { d["error"] = ex.Message; }
		return d;
	}

	[DllImport("user32")] private static extern IntPtr GetForegroundWindow();

	private Scenario LoadedScenario()
	{
		if (scenarioLoading || !BveHacker.IsScenarioCreated)
		{
			throw new BridgeException("NO_SCENARIO", "No scenario loaded (title screen or loading)");
		}
		return BveHacker.Scenario;
	}

	private static double Within(Dictionary<string, object> arguments, string name, double fallback, double min, double max)
	{
		if (!arguments.ContainsKey(name)) return fallback;
		double value = Number(arguments, name);
		if (value < min || value > max)
		{
			throw new BridgeException("OUT_OF_RANGE", name + " must be " + min + "-" + max);
		}
		return value;
	}

	private void ReportProfile(string section, Dictionary<string, object> arguments, Dictionary<string, object> response)
	{
		response["running"] = RenderProfiler.Running;
		if (RenderProfiler.Running) response["frames"] = RenderProfiler.Frames;
		ProfileResult result = RenderProfiler.Result ?? throw new BridgeException("NOT_FOUND", RenderProfiler.Running ? "The first profile is still running" : "No profile has been taken yet");
		int top = (int)Within(arguments, "top", 15, 1, MaxRows);
		string sort = Get(arguments, "sort") as string;
		switch (section)
		{
		case "summary":
			response["profile"] = result.Summary;
			response["files"] = profileFiles;
			break;
		case "models":
			if (result.Detail != ProfileDetail.Model) throw new BridgeException("NOT_FOUND", "The last profile was not taken with detail=model");
			response["measured_models"] = result.Models.Count;
			response["models"] = ProfileResult.ModelTable.Top(result.Models, sort ?? "cpu_ms_per_frame", top);
			break;
		case "blocks":
			if (result.Detail == ProfileDetail.Frame) throw new BridgeException("NOT_FOUND", "The last profile was taken with detail=frame");
			response["measured_blocks"] = result.Blocks.Count;
			response["blocks"] = ProfileResult.BlockTable.Top(result.Blocks, sort ?? "cpu_ms_per_frame", top);
			break;
		default:
			throw new BridgeException("BAD_REQUEST", "section must be summary, models or blocks");
		}
	}

	private void ResourceStats(Dictionary<string, object> arguments, Dictionary<string, object> response)
	{
		string kind = Get(arguments, "kind") as string ?? "summary";
		if (kind != "summary" && kind != "models" && kind != "blocks" && kind != "textures")
		{
			throw new BridgeException("BAD_REQUEST", "kind must be summary, models, blocks or textures");
		}
		int top = (int)Within(arguments, "top", 15, 1, MaxRows);
		string sort = Get(arguments, "sort") as string;
		double? from = arguments.ContainsKey("from_m") ? Number(arguments, "from_m") : (double?)null, to = arguments.ContainsKey("to_m") ? Number(arguments, "to_m") : (double?)null;
		double hashBudget = Within(arguments, "hash_budget_ms", 0, 0, 10000);
		ResourceInventory inventory = ResourceInventory.Collect(BveHacker.BveTypes, LoadedScenario(), scenarioGeneration);
		try
		{
			if (hashBudget > 0) response["same_content"] = inventory.FindSameContent(hashBudget);
			response["resources"] = inventory.Summary();
			switch (kind)
			{
			case "models":
				response["models"] = ResourceInventory.ModelTable.Top(inventory.Models, sort ?? "triangles_placed", top);
				break;
			case "blocks":
				response["blocks"] = ResourceInventory.BlockTable.Top(inventory.Blocks.Where(b => (from == null || (b.Index + 1) * 25 > from) && (to == null || b.Index * 25 < to)), sort ?? "models", top);
				break;
			case "textures":
				response["textures"] = ResourceInventory.TextureTable.Top(inventory.Textures, sort ?? "bytes_estimated", top);
				break;
			}
			if (Get(arguments, "export") is bool export && export)
			{
				string folder = ProfileFiles.NewFolder("resources", Get(arguments, "label") as string);
				Dictionary<string, object> summary = inventory.Summary();
				var files = new Dictionary<string, Func<string>>
				{
					{ "models.csv", () => ResourceInventory.ModelTable.Csv(inventory.Models) },
					{ "blocks.csv", () => ResourceInventory.BlockTable.Csv(inventory.Blocks) },
					{ "textures.csv", () => ResourceInventory.TextureTable.Csv(inventory.Textures) },
					{ "summary.json", () => ProfileFiles.Json(summary) },
				};
				ProfileFiles.WriteInBackground(folder, files);
				response["files"] = files.Keys.ToDictionary(k => k, k => (object)Path.Combine(folder, k));
			}
		}
		finally
		{
			inventory.ReleaseReferences();
		}
	}
}
