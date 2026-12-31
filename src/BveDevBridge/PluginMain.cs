
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using Timer = System.Windows.Forms.Timer;
using BveEx.PluginHost;
using BveEx.PluginHost.Plugins;
using BveEx.PluginHost.Plugins.Extensions;
using BveTypes.ClassWrappers;
using ObjectiveHarmonyPatch;
using TypeWrapping;

namespace BveDevBridge;

[Plugin(PluginType.Extension)]
public sealed partial class PluginMain : AssemblyPluginBase, IExtension
{
	private sealed class PingSnapshot
	{
		public readonly bool Scenario;

		public readonly int Generation;

		public readonly string DrawError;

		public readonly Dictionary<string, object> LastRestore;

		public readonly Dictionary<string, object> LoadDialog;

		public readonly Lease Lease;

		public readonly string ScenarioPath;

		public PingSnapshot(bool scenario, int generation, string drawError, Dictionary<string, object> lastRestore, Dictionary<string, object> loadDialog = null, Lease lease = null, string scenarioPath = null)
		{
			ScenarioPath = scenarioPath;
			Scenario = scenario;
			Generation = generation;
			DrawError = drawError;
			LastRestore = lastRestore;
			LoadDialog = loadDialog;
			Lease = lease;
		}
	}

	/// <summary>Who is driving BVE. Immutable, so the UDP thread can read it without locking.</summary>
	internal sealed class Lease
	{
		public readonly string Owner;

		public readonly DateTime ExpiresUtc;

		public readonly DateTime SinceUtc;

		public Lease(string owner, DateTime since, DateTime expires)
		{
			Owner = owner;
			SinceUtc = since;
			ExpiresUtc = expires;
		}

		public bool Active => DateTime.UtcNow < ExpiresUtc;

		public Dictionary<string, object> Describe() => new Dictionary<string, object>
		{
			{ "owner", Owner },
			{ "since", SinceUtc.ToLocalTime().ToString("HH:mm:ss") },
			{ "expires", ExpiresUtc.ToLocalTime().ToString("HH:mm:ss") },
			{ "seconds_left", Math.Max(0, (int)(ExpiresUtc - DateTime.UtcNow).TotalSeconds) },
		};
	}

	internal const string BridgeVersion = "0.8.0";

	private readonly BridgeDiagnostics diagnostics = BridgeDiagnostics.Open();

	private readonly Control dispatcher;

	private readonly UdpTransport transport;

	private Timer pollTimer;

	private PingSnapshot published = new PingSnapshot(scenario: false, 0, null, null);

	private long lastFrame;

	private long nextSnapshotAt;

	private int pollPosted;

	private bool polling;

	private int disposed;

	private readonly FrameCapture capture = new FrameCapture();

	private readonly ViewControl view = new ViewControl();

	private readonly LoadMonitor loads = new LoadMonitor();

	private readonly ProcessStats stats = new ProcessStats();

	private Lease lease;

	private readonly PerfMonitor perf = new PerfMonitor();

	private readonly LightControl light = new LightControl();

	private readonly DrawRangeControl drawRange = new DrawRangeControl();

	private string reloadPolicy;

	private Dictionary<string, object> loadDialogState;

	private string openRequest;

	private bool openInProgress;

	private string scenarioPath;

	private static readonly HashSet<string> Mutating = new HashSet<string> { "goto", "speed", "pause", "reload", "fcam", "camera", "load_dialog", "load_policy", "open_scenario", "time", "light", "draw_range", "profile_start", "profile_cut", "profile_stop", "auto_run_start", "auto_run_stop", "model_trial" };

	private static readonly HashSet<string> LoadSafe = new HashSet<string> { "load_errors", "load_dialog", "load_policy", "claim", "release", "memory", "sheet", "last_screenshot", "open_scenario", "diff", "perf", "profile_stop", "profile_report", "system_counters", "memory_snapshot", "memory_snapshots", "memory_diff", "auto_run_status", "auto_run_report" };

	private HarmonyPatch panelDrawPrefix;

	private HarmonyPatch assistantDrawPrefix;

	private bool reloadSkipStructures;

	private HarmonyPatch mainDrawPatch;

	private HarmonyPatch objectDrawPrefix;

	private HarmonyPatch objectDrawPostfix;

	private string patchError;

	private string overlayPatchError;

	private string viewError;

	private int scenarioGeneration;

	private bool scenarioLoading;

	private bool reloadRequested;

	private bool reloadInProgress;

	private double? restoreLocation;

	private bool restorePending;

	private Dictionary<string, object> lastRestore;

	public PluginMain(PluginBuilder builder)
		: base(builder)
	{
		ImageSafety.Initialize();
		dispatcher = (Control)BveHacker.MainFormSource;
		try
		{
			transport = new UdpTransport(SchedulePoll, RespondToPing, () => Volatile.Read(ref published).Generation, diagnostics);
		}
		catch (SocketException ex)
		{
			Trace.WriteLine("BveDevBridge unavailable: " + ex.Message);
			diagnostics?.Dispose();
			return;
		}
		InstallPatches();
		InitializeProfiling();
		BveHacker.ScenarioOpened += new ScenarioOpenedEventHandler(OnScenarioOpened);
		BveHacker.ScenarioClosed += new ScenarioClosedEventHandler(OnScenarioClosed);
		BveHacker.ScenarioCreated += new ScenarioCreatedEventHandler(OnScenarioCreated);
		PublishPing(scenario: false);
		EnsureTimer();
		transport.Start();
	}

	public override void Dispose()
	{
		Volatile.Write(ref disposed, 1);
		transport?.Dispose();
		if (snapshots != null)
		{
			DisposeProfiling();
		}
		autoRun?.Finish("bve_closing");
		modelTrial?.Clear();
		BveHacker.ScenarioOpened -= new ScenarioOpenedEventHandler(OnScenarioOpened);
		BveHacker.ScenarioClosed -= new ScenarioClosedEventHandler(OnScenarioClosed);
		BveHacker.ScenarioCreated -= new ScenarioCreatedEventHandler(OnScenarioCreated);
		if (pollTimer != null)
		{
			pollTimer.Stop();
			((Component)(object)pollTimer).Dispose();
			pollTimer = null;
		}
		HarmonyPatch obj = mainDrawPatch;
		if (obj != null)
		{
			obj.Dispose();
		}
		HarmonyPatch obj2 = objectDrawPrefix;
		if (obj2 != null)
		{
			obj2.Dispose();
		}
		panelDrawPrefix?.Dispose();
		assistantDrawPrefix?.Dispose();
		HarmonyPatch obj3 = objectDrawPostfix;
		if (obj3 != null)
		{
			obj3.Dispose();
		}
		diagnostics?.Dispose();
	}

	private void InstallPatches()
	{
		try
		{
			ClassMemberSet classInfoOf = BveHacker.BveTypes.GetClassInfoOf<MainForm>();
			MethodBase mainDraw = classInfoOf.GetSourceMethodOf("Draw", (Type[])null).Source;
			mainDrawPatch = HarmonyPatch.Patch("BveDevBridge", mainDraw, (PatchType)1);
			try { Profiling.CpuClock.Bind(); PerfMonitor.InstallTimers(mainDraw, BveHacker.BveTypes.GetClassInfoOf<Direct3DProvider>().GetSourceMethodOf(nameof(Direct3DProvider.Render)).Source); }
			catch (Exception ex) { Trace.WriteLine("BveDevBridge: the frame is not timed: " + ex.Message); }
			mainDrawPatch.Invoked += (PatchInvokedEventHandler)delegate(object s, PatchInvokedEventArgs e)
			{
				diagnostics?.Record(BridgeDiagnostics.Event.Draw);
				perf.OnFrame();
				AutoRunFrame();
				capture.OnFrameDrawn();
				Interlocked.Exchange(ref lastFrame, capture.FrameCount);
				RefreshPing();
				return PatchInvokationResult.DoNothing(e);
			};
			MethodInfo source = BveHacker.BveTypes.GetClassInfoOf<ObjectDrawer>().GetSourceMethodOf("Draw", (Type[])null).Source;
			objectDrawPrefix = HarmonyPatch.Patch("BveDevBridge", (MethodBase)source, (PatchType)0);
			objectDrawPrefix.Invoked += (PatchInvokedEventHandler)delegate(object s, PatchInvokedEventArgs e)
			{
				perf.ObjectsBegin();
				ObjectDrawer drawer = ObjectDrawer.FromSource(e.Instance);
				try { drawRange.BeforeDraw(drawer); }
				catch (Exception ex3) { viewError = "draw_range: " + ex3.Message; drawRange.Reset(); }
				if (view.Active)
				{
					try { view.BeforeDraw(drawer); }
					catch (Exception ex2) { viewError = ex2.GetType().Name + ": " + ex2.Message; view.Reset(); }
				}
				try { view.RecordFrame(drawer); }
				catch (Exception) { }
				return PatchInvokationResult.DoNothing(e);
			};
			objectDrawPostfix = HarmonyPatch.Patch("BveDevBridge", (MethodBase)source, (PatchType)1);
			objectDrawPostfix.Invoked += (PatchInvokedEventHandler)delegate(object s, PatchInvokedEventArgs e)
			{
				view.AfterDraw(ObjectDrawer.FromSource(e.Instance));
				perf.ObjectsEnd();
				return PatchInvokationResult.DoNothing(e);
			};
		}
		catch (Exception ex)
		{
			patchError = ex.GetType().Name + ": " + ex.Message;
			Trace.WriteLine("BveDevBridge draw hooks unavailable: " + patchError);
			return;
		}
		// Hiding the cab panel / overlays is optional; a failure here must not disable the other hooks.
		try
		{
			MethodInfo panelDraw = BveHacker.BveTypes.GetClassInfoOf<VehiclePanel>().GetSourceMethodOf("Draw", (Type[])null).Source;
			panelDrawPrefix = HarmonyPatch.Patch("BveDevBridge", (MethodBase)panelDraw, (PatchType)0);
			panelDrawPrefix.Invoked += (PatchInvokedEventHandler)delegate(object s, PatchInvokedEventArgs e)
			{
				return view.SuppressPanel ? new PatchInvokationResult(SkipModes.SkipOriginal) : PatchInvokationResult.DoNothing(e);
			};
			MethodInfo assistantDraw = BveHacker.BveTypes.GetClassInfoOf<AssistantSet>().GetSourceMethodOf("Draw", (Type[])null).Source;
			assistantDrawPrefix = HarmonyPatch.Patch("BveDevBridge", (MethodBase)assistantDraw, (PatchType)0);
			assistantDrawPrefix.Invoked += (PatchInvokedEventHandler)delegate(object s, PatchInvokedEventArgs e)
			{
				return view.SuppressOverlays ? new PatchInvokationResult(SkipModes.SkipOriginal) : PatchInvokationResult.DoNothing(e);
			};
		}
		catch (Exception ex)
		{
			overlayPatchError = ex.GetType().Name + ": " + ex.Message;
			Trace.WriteLine("BveDevBridge panel/overlay hooks unavailable: " + overlayPatchError);
		}
	}

	private void OnScenarioOpened(ScenarioOpenedEventArgs args)
	{
		scenarioLoading = true;
		lastRestore = null;
		string path = args.ScenarioInfo?.Path;
		loads.OnOpened(path, reloadPolicy);
		reloadPolicy = null;
		openInProgress = false;
		scenarioPath = path;
		loadDialogState = null;
		ProfilingScenarioOpened();
		try { stats.LoadStarted(path, args.IsReload || reloadInProgress, reloadInProgress && reloadSkipStructures); }
		catch (Exception) { }
		light.Forget();
		if (!args.IsReload && !reloadInProgress)
		{
			drawRange.Reset();
			view.Reset();
			restoreLocation = null;
			restorePending = false;
		}
		PublishPing(scenario: false);
	}

	private void OnScenarioClosed(EventArgs args)
	{
		diagnostics?.Record(BridgeDiagnostics.Event.ScenarioClosed);
		if (loads.AwaitingSettle) loads.OnAborted();
		ProfilingScenarioClosed();
		autoRun?.Finish("scenario_closed");
		modelTrial?.Clear();
		scenarioLoading = true;
		PublishPing(scenario: false);
	}

	private void OnScenarioCreated(ScenarioCreatedEventArgs args)
	{
		diagnostics?.Record(BridgeDiagnostics.Event.ScenarioCreated);
		scenarioGeneration++;
		scenarioLoading = false;
		restorePending = restoreLocation.HasValue;
		loadedSnapshotDue = true;
		try
		{
			List<Dictionary<string, object>> errors = LoadMonitor.ReadErrors(BveHacker.LoadingProgressForm.ErrorListView);
			loads.OnCreated(errors);
			stats.LoadFinished(errors.Count, Profiling.ModelFiles.Totals());
		}
		catch (Exception) { }
		loadDialogState = null;
		PublishPing(scenario: false);
	}

	private void PublishPing(bool scenario)
	{
		Volatile.Write(ref published, new PingSnapshot(scenario, scenarioGeneration, patchError, lastRestore, loadDialogState, lease, scenarioPath));
	}

	private void RefreshPing(bool force = false)
	{
		long timestamp = Stopwatch.GetTimestamp();
		if (force || timestamp >= nextSnapshotAt)
		{
			nextSnapshotAt = timestamp + Stopwatch.Frequency / 10;
			PublishPing(!scenarioLoading && BveHacker.IsScenarioCreated);
		}
	}

	private Dictionary<string, object> RespondToPing(Dictionary<string, object> response)
	{
		PingSnapshot pingSnapshot = Volatile.Read(ref published);
		response["frame"] = Interlocked.Read(ref lastFrame);
		response["scenario_generation"] = pingSnapshot.Generation;
		response["scenario"] = pingSnapshot.Scenario;
		response["draw_hooks"] = pingSnapshot.DrawError == null;
		if (pingSnapshot.DrawError != null)
		{
			response["draw_hooks_error"] = pingSnapshot.DrawError;
		}
		if (pingSnapshot.LastRestore != null)
		{
			response["last_restore"] = pingSnapshot.LastRestore;
		}
		if (pingSnapshot.LoadDialog != null)
		{
			response["load_dialog"] = pingSnapshot.LoadDialog;
		}
		response["scenario_path"] = pingSnapshot.ScenarioPath;
		Lease current = pingSnapshot.Lease;
		response["lease"] = current != null && current.Active ? current.Describe() : null;
		if (autoRun != null && autoRun.Running)
		{
			response["auto_run"] = true;
		}
		if (Profiling.RenderProfiler.Running)
		{
			response["profiling"] = true; // frame times are higher than usual while hooks are installed
		}
		try { response["memory"] = stats.Snapshot(); }
		catch (Exception) { }
		response["ok"] = true;
		return response;
	}

	private void EnsureTimer()
	{
		diagnostics?.Record(BridgeDiagnostics.Event.EnsureTimer);
		if (pollTimer == null && transport != null && SynchronizationContext.Current is WindowsFormsSynchronizationContext)
		{
			pollTimer = new Timer
			{
				Interval = 20
			};
			pollTimer.Tick += delegate
			{
				diagnostics?.Record(BridgeDiagnostics.Event.TimerTick);
				Poll();
			};
			pollTimer.Start();
			diagnostics?.Record(BridgeDiagnostics.Event.TimerStarted);
		}
	}

	private void SchedulePoll()
	{
		if (Volatile.Read(ref disposed) != 0 || dispatcher == null || !dispatcher.IsHandleCreated || Interlocked.Exchange(ref pollPosted, 1) != 0)
		{
			return;
		}
		try
		{
			dispatcher.BeginInvoke((Delegate)(Action)delegate
			{
				Volatile.Write(ref pollPosted, 0);
				Poll();
				if (!polling && transport.HasPending)
				{
					SchedulePoll();
				}
			});
		}
		catch (InvalidOperationException)
		{
			Volatile.Write(ref pollPosted, 0);
		}
	}

	public override void Tick(TimeSpan elapsed)
	{
		diagnostics?.Record(BridgeDiagnostics.Event.Tick);
		if (pollTimer == null)
		{
			EnsureTimer();
		}
		AutoRunTick();
		Poll();
	}

	private void Poll()
	{
		diagnostics?.Record(BridgeDiagnostics.Event.Poll);
		if (transport == null || Volatile.Read(ref disposed) != 0 || polling)
		{
			return;
		}
		if (dispatcher != null && dispatcher.InvokeRequired)
		{
			SchedulePoll();
			return;
		}
		polling = true;
		try
		{
			RestoreAfterReload();
			WatchLoadDialog();
			StartPendingOpen();
			WatchProfiling();
			WatchAutoRun();
			RefreshPing();
			for (int i = 0; i < 8; i++)
			{
				if (!transport.TryTake(out var request))
				{
					break;
				}
				diagnostics?.Record(BridgeDiagnostics.Event.Dispatch);
				if (request.IsExpired)
				{
					diagnostics?.Record(BridgeDiagnostics.Event.Expired);
					UdpTransport.SetError(request.Response, "EXPIRED", "Request expired before BVE could execute it");
				}
				else if (request.Generation != scenarioGeneration && !LoadSafe.Contains(request.Command ?? ""))
				{
					UdpTransport.SetError(request.Response, "NO_SCENARIO", "Scenario changed before the request could execute");
				}
				else
				{
					Handle(request);
				}
				transport.Complete(request);
				if (reloadRequested)
				{
					ScheduleReload();
					break;
				}
				if (openRequest != null)
				{
					break;
				}
			}
		}
		finally
		{
			polling = false;
		}
	}

	private void RestoreAfterReload()
	{
		if (!restorePending || !BveHacker.IsScenarioCreated)
		{
			return;
		}
		restorePending = false;
		double value = restoreLocation.Value;
		restoreLocation = null;
		Dictionary<string, object> dictionary = new Dictionary<string, object>
		{
			{ "requested_m", value },
			{ "generation", scenarioGeneration }
		};
		try
		{
			VehicleLocation vehicleLocation = BveHacker.Scenario.VehicleLocation;
			if (value > (double)vehicleLocation.LimitLocation)
			{
				throw new BridgeException("OUT_OF_RANGE", "Saved position is beyond the reloaded map's limit");
			}
			vehicleLocation.SetLocation(value, false);
			vehicleLocation.SetSpeed(0.0);
			dictionary["distance_m"] = vehicleLocation.Location;
			dictionary["ok"] = Math.Abs(vehicleLocation.Location - value) <= 0.5;
		}
		catch (Exception ex)
		{
			dictionary["ok"] = false;
			dictionary["error"] = ex.Message;
		}
		lastRestore = dictionary;
		RefreshPing(force: true);
	}

	private void ScheduleReload()
	{
		reloadRequested = false;
		reloadInProgress = true;
		PublishPing(scenario: false);
		try
		{
			dispatcher.BeginInvoke((Delegate)(Action)delegate
			{
				try
				{
					MainForm mainForm = BveHacker.MainForm;
					mainForm.LoadScenario(mainForm.CurrentScenarioInfo, reloadSkipStructures);
				}
				catch (Exception exception2)
				{
					CancelReload(exception2);
				}
				finally
				{
					reloadInProgress = false;
					Poll();
				}
			});
		}
		catch (InvalidOperationException exception)
		{
			CancelReload(exception);
			reloadInProgress = false;
		}
	}

	private void CancelReload(Exception exception)
	{
		restoreLocation = null;
		restorePending = false;
		Trace.WriteLine("BveDevBridge reload failed: " + exception);
	}

	private void StartPendingOpen()
	{
		if (openRequest == null || reloadInProgress)
		{
			return;
		}
		// BVE's own "select scenario" dialog may be open (e.g. right after start-up); close it first and open
		// the requested file on a later tick, once its modal loop has ended.
		Form select = null;
		try { select = BveHacker.MainForm.ScenarioSelectForm?.Src as Form; }
		catch (Exception) { }
		if (select != null && select.Visible)
		{
			if (select.Modal)
			{
				select.DialogResult = DialogResult.Cancel;
			}
			return;
		}
		string path = openRequest;
		openRequest = null;
		openInProgress = true;
		PublishPing(scenario: false);
		try
		{
			dispatcher.BeginInvoke((Delegate)(Action)delegate
			{
				try
				{
					BveHacker.MainForm.OpenScenario(path);
				}
				catch (Exception ex)
				{
					openInProgress = false;
					reloadPolicy = null;
					Trace.WriteLine("BveDevBridge open failed: " + ex);
				}
				finally
				{
					Poll();
				}
			});
		}
		catch (InvalidOperationException)
		{
			openInProgress = false;
		}
	}

	private void OpenScenarioCommand(Dictionary<string, object> arguments, Dictionary<string, object> response)
	{
		if (scenarioLoading && BveHacker.IsScenarioCreated == false && (reloadInProgress || openInProgress))
		{
			throw new BridgeException("BUSY", "A scenario is being loaded");
		}
		if (openRequest != null || reloadRequested || reloadInProgress || openInProgress)
		{
			throw new BridgeException("BUSY", "A load is already queued");
		}
		if (LoadMonitor.IsDialogOpen(BveHacker.LoadingProgressFormSource as Form))
		{
			throw new BridgeException("BUSY", "BVE is waiting at the load-error dialog; answer it with load_dialog first");
		}
		string path = Get(arguments, "path") as string;
		if (string.IsNullOrWhiteSpace(path) || !System.IO.Path.IsPathRooted(path))
		{
			throw new BridgeException("BAD_REQUEST", "path must be an absolute path to a scenario .txt file");
		}
		if (!System.IO.File.Exists(path))
		{
			throw new BridgeException("NOT_FOUND", "Scenario file not found: " + path);
		}
		string policy = Get(arguments, "auto_continue") as string;
		if (policy != null && !LoadMonitor.IsValidPolicy(policy))
		{
			throw new BridgeException("BAD_REQUEST", "auto_continue must be never, known or always");
		}
		reloadPolicy = policy ?? LoadMonitor.Known;
		restoreLocation = null;
		restorePending = false;
		openRequest = path;
		response["opening"] = path;
		response["auto_continue"] = reloadPolicy;
		response["previous_generation"] = scenarioGeneration;
		response["ok"] = true;
	}

	private long nextDialogCheck;

	private void WatchLoadDialog()
	{
		long now = Stopwatch.GetTimestamp();
		if (now < nextDialogCheck)
		{
			return;
		}
		nextDialogCheck = now + Stopwatch.Frequency / 4;
		try
		{
			WatchLoadDialogCore();
		}
		catch (Exception ex)
		{
			Trace.WriteLine("BveDevBridge load dialog watch failed: " + ex.Message);
		}
	}

	private void WatchLoadDialogCore()
	{
		Form form = BveHacker.LoadingProgressFormSource as Form;
		if (!LoadMonitor.IsDialogOpen(form))
		{
			if (loads.AwaitingSettle && !scenarioLoading)
			{
				loads.SettleIfDone(form?.DialogResult ?? DialogResult.None, BveHacker.IsScenarioCreated);
			}
			if (loadDialogState != null && !scenarioLoading)
			{
				loadDialogState = null;
				RefreshPing(force: true);
			}
			return;
		}
		loads.DialogSeen();
		List<Dictionary<string, object>> errors = LoadMonitor.ReadErrors(BveHacker.LoadingProgressForm.ErrorListView);
		List<Dictionary<string, object>> fresh = loads.NewErrors(errors);
		DialogResult? decision = loads.Decide(errors);
		if (decision.HasValue)
		{
			form.DialogResult = decision.Value;
			loadDialogState = null;
		}
		else
		{
			loadDialogState = new Dictionary<string, object>
			{
				{ "open", true }, { "errors", errors.Count }, { "new_errors", fresh.Count },
				{ "policy", loads.ActivePolicy }, { "has_baseline", loads.HasBaseline },
			};
		}
		RefreshPing(force: true);
	}

	private void LoadCommands(string command, Dictionary<string, object> arguments, Dictionary<string, object> response)
	{
		Form form = BveHacker.LoadingProgressFormSource as Form;
		bool open = LoadMonitor.IsDialogOpen(form);
		List<Dictionary<string, object>> errors = LoadMonitor.ReadErrors(BveHacker.LoadingProgressForm?.ErrorListView);
		switch (command)
		{
		case "load_errors":
		{
			List<Dictionary<string, object>> fresh = loads.NewErrors(errors);
			int limit = arguments.ContainsKey("limit") ? Math.Max(1, Math.Min(500, (int)Number(arguments, "limit"))) : 200;
			response["dialog_open"] = open;
			response["loading"] = scenarioLoading;
			response["count"] = errors.Count;
			response["new_count"] = fresh.Count;
			response["has_baseline"] = loads.HasBaseline;
			response["errors"] = errors.Count > limit ? errors.GetRange(0, limit) : errors;
			response["new_errors"] = fresh.Count > limit ? fresh.GetRange(0, limit) : fresh;
			response["truncated"] = errors.Count > limit;
			response["policy"] = loads.ActivePolicy;
			response["default_policy"] = loads.DefaultPolicy;
			response["last_decision"] = loads.LastDecision;
			break;
		}
		case "load_dialog":
		{
			string action = Get(arguments, "action") as string;
			if (action != "continue" && action != "abort")
			{
				throw new BridgeException("BAD_REQUEST", "action must be continue or abort");
			}
			if (!open)
			{
				throw new BridgeException("NOT_FOUND", "BVE is not showing the load-error dialog");
			}
			int fresh = loads.NewErrors(errors).Count;
			loads.Record(action, "command", errors.Count, fresh);
			if (action == "continue")
			{
				loads.OnContinued(errors);
				form.DialogResult = DialogResult.Ignore;
			}
			else
			{
				loads.OnAborted();
				restoreLocation = null;
				restorePending = false;
				form.DialogResult = DialogResult.Cancel;
			}
			loadDialogState = null;
			response["action"] = action;
			response["errors"] = errors.Count;
			break;
		}
		case "load_policy":
		{
			string policy = Get(arguments, "policy") as string;
			if (!LoadMonitor.IsValidPolicy(policy))
			{
				throw new BridgeException("BAD_REQUEST", "policy must be never, known or always");
			}
			loads.SetDefaultPolicy(policy);
			response["default_policy"] = policy;
			break;
		}
		}
		response["ok"] = true;
	}

	private void LeaseCommands(string command, Dictionary<string, object> arguments, Dictionary<string, object> response)
	{
		string owner = (Get(arguments, "owner") as string ?? "").Trim();
		bool force = Get(arguments, "force") is bool f && f;
		Lease current = lease != null && lease.Active ? lease : null;
		if (owner.Length == 0 || owner.Length > 80)
		{
			throw new BridgeException("BAD_REQUEST", "owner must be 1-80 characters (e.g. the chat or task name)");
		}
		if (command == "claim")
		{
			double ttl = arguments.ContainsKey("ttl_s") ? Number(arguments, "ttl_s") : 900.0;
			if (ttl < 30 || ttl > 4 * 3600)
			{
				throw new BridgeException("OUT_OF_RANGE", "ttl_s must be 30-14400");
			}
			if (current != null && current.Owner != owner && !force)
			{
				response["lease"] = current.Describe();
				throw new BridgeException("LOCKED", "BVE is in use by '" + current.Owner + "' until " + current.ExpiresUtc.ToLocalTime().ToString("HH:mm:ss") + "; pass force=true only if that work has stopped");
			}
			if (current != null && current.Owner != owner)
			{
				response["taken_over_from"] = current.Describe();
			}
			DateTime now = DateTime.UtcNow;
			lease = new Lease(owner, current != null && current.Owner == owner ? current.SinceUtc : now, now.AddSeconds(ttl));
		}
		else
		{
			if (current != null && current.Owner != owner && !force)
			{
				response["lease"] = current.Describe();
				throw new BridgeException("LOCKED", "Held by '" + current.Owner + "'");
			}
			lease = null;
		}
		response["lease"] = lease?.Describe();
		RefreshPing(force: true);
		response["ok"] = true;
	}

	/// <summary>Mutating commands need the lease holder's name while a lease is active; each such call renews it.</summary>
	private void CheckLease(string command, Dictionary<string, object> arguments)
	{
		if (!Mutating.Contains(command))
		{
			return;
		}
		Lease current = lease != null && lease.Active ? lease : null;
		if (current == null)
		{
			return;
		}
		string owner = (Get(arguments, "owner") as string ?? "").Trim();
		if (owner != current.Owner)
		{
			throw new BridgeException("LOCKED", "BVE is in use by '" + current.Owner + "' until " + current.ExpiresUtc.ToLocalTime().ToString("HH:mm:ss") + (owner.Length == 0 ? "; pass owner" : ""));
		}
		TimeSpan ttl = current.ExpiresUtc - current.SinceUtc;
		lease = new Lease(current.Owner, current.SinceUtc, DateTime.UtcNow.Add(TimeSpan.FromSeconds(Math.Max(300, Math.Min(ttl.TotalSeconds, 4 * 3600)))));
	}

	private void Handle(UdpTransport.Request request)
	{
		Dictionary<string, object> response = request.Response;
		Dictionary<string, object> arguments = request.Arguments;
		string command = request.Command;
		try
		{
			response["frame"] = capture.FrameCount;
			response["scenario_generation"] = scenarioGeneration;
			if (command == "claim" || command == "release")
			{
				LeaseCommands(command, arguments, response);
				return;
			}
			CheckLease(command, arguments);
			EndAutoRunBefore(command);
			if (command == "load_errors" || command == "load_dialog" || command == "load_policy")
			{
				LoadCommands(command, arguments, response);
				return;
			}
			if (command == "open_scenario")
			{
				OpenScenarioCommand(arguments, response);
				return;
			}
			if (command == "perf")
			{
				double window = arguments.ContainsKey("window_s") ? Math.Max(0.2, Math.Min(10.0, Number(arguments, "window_s"))) : 2.0;
				response["perf"] = perf.Describe(window);
				response["display"] = DisplayState();
				response["ok"] = true;
				return;
			}
			if (command == "diff")
			{
				string outPath = Get(arguments, "path") as string;
				outPath = ImageSafety.OutputPath(outPath, "diff", string.IsNullOrEmpty(outPath) || !outPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase));
				int threshold = arguments.ContainsKey("threshold") ? Math.Max(1, Math.Min(255, (int)Number(arguments, "threshold"))) : 24;
				response["diff"] = ImageDiff.Compare(Get(arguments, "before") as string, Get(arguments, "after") as string, outPath, threshold);
				response["ok"] = true;
				return;
			}
			if (command == "memory")
			{
				response["memory"] = stats.Snapshot();
				response["loads"] = stats.Loads();
				response["ok"] = true;
				return;
			}
			if (command == "sheet")
			{
				object[] paths = Get(arguments, "paths") as object[] ?? (Get(arguments, "paths") as System.Collections.ArrayList)?.ToArray();
				object[] captions = Get(arguments, "captions") as object[] ?? (Get(arguments, "captions") as System.Collections.ArrayList)?.ToArray();
				if (paths == null)
				{
					throw new BridgeException("BAD_REQUEST", "paths must be a list");
				}
				string outPath = Get(arguments, "path") as string;
				outPath = ImageSafety.OutputPath(outPath, "sheet", string.IsNullOrEmpty(outPath) || !outPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase));
				response["sheet"] = FrameCapture.ContactSheet(Array.ConvertAll(paths, x => x as string), captions == null ? null : Array.ConvertAll(captions, x => x as string),
					arguments.ContainsKey("columns") ? (int)Number(arguments, "columns") : 4,
					arguments.ContainsKey("tile_width") ? (int)Number(arguments, "tile_width") : 480, outPath);
				response["ok"] = true;
				return;
			}
			if (command == "last_screenshot")
			{
				response["screenshot"] = capture.Last;
				response["pending"] = capture.HasPending;
				response["ok"] = true;
				return;
			}
			if (ProfilingCommands(command, arguments, response) || AutoRunCommands(command, arguments, response) || ModelTrialCommands(command, arguments, response))
			{
				return;
			}
			if (scenarioLoading || !BveHacker.IsScenarioCreated)
			{
				throw new BridgeException("NO_SCENARIO", "No scenario loaded (title screen or loading)");
			}
			Scenario val = BveHacker.Scenario ?? throw new BridgeException("NO_SCENARIO", "No scenario loaded");
			VehicleLocation val2 = val.VehicleLocation ?? throw new BridgeException("NO_SCENARIO", "No vehicle location");
			TimeManager timeManager = val.TimeManager;
			switch (command)
			{
			case "goto":
				Goto(arguments, response, val, val2);
				break;
			case "speed":
			{
				double num2 = Number(arguments, "speed_kmh");
				if (Math.Abs(num2) > 500.0)
				{
					throw new BridgeException("OUT_OF_RANGE", "speed_kmh must be within ±500");
				}
				val2.SetSpeed(num2 / 3.6);
				break;
			}
			case "pause":
				if (!(Get(arguments, "paused") is bool flag))
				{
					throw new BridgeException("BAD_REQUEST", "Expected boolean paused");
				}
				if (flag != ((int)timeManager.State == 1))
				{
					timeManager.State = (flag ? TimeManager.GameState.Paused : TimeManager.GameState.Forward);
				}
				response["requested_paused"] = flag;
				if (flag != ((int)timeManager.State == 1))
				{
					throw new BridgeException("STATE_UNCHANGED", "BVE did not switch to the requested pause state");
				}
				break;
			case "reload":
			{
				if (reloadRequested || openRequest != null || openInProgress)
				{
					throw new BridgeException("BUSY", "A load is already queued");
				}
				object obj2 = Get(arguments, "keep_position");
				bool flag3 = false;
				int num4;
				if (obj2 is bool)
				{
					flag3 = (bool)obj2;
					num4 = 1;
				}
				else
				{
					num4 = 0;
				}
				bool flag4 = num4 == 0 || flag3;
				restoreLocation = (flag4 ? new double?(val2.Location) : null);
				restorePending = false;
				lastRestore = null;
				object structuresArg = Get(arguments, "structures");
				if (structuresArg != null && !(structuresArg is bool))
				{
					throw new BridgeException("BAD_REQUEST", "structures must be true or false");
				}
				// structures=false: BVE re-reads the map and other files but keeps the structure models already
				// loaded (MainForm.LoadScenario's skip flag). Much lighter on memory; edited .x files are not re-read.
				reloadSkipStructures = structuresArg is bool reloadStructures && !reloadStructures;
				string policyArg = Get(arguments, "auto_continue") as string;
				if (policyArg != null && !LoadMonitor.IsValidPolicy(policyArg))
				{
					throw new BridgeException("BAD_REQUEST", "auto_continue must be never, known or always");
				}
				reloadPolicy = policyArg ?? LoadMonitor.Known;
				response["auto_continue"] = reloadPolicy;
				reloadRequested = true;
				response["reloading"] = true;
				response["structures_reloaded"] = !reloadSkipStructures;
				response["restore_to_m"] = restoreLocation;
				response["previous_generation"] = scenarioGeneration;
				break;
			}
			case "screenshot":
			{
				if (patchError != null)
				{
					throw new BridgeException("CAPTURE_FAILED", "Draw hooks unavailable: " + patchError);
				}
				Func<int, int, List<LabelProjector.Label>> labeler = null;
				if (Get(arguments, "labels") is bool wantLabels && wantLabels)
				{
					var options = new LabelProjector.Options
					{
						RangeM = arguments.ContainsKey("label_range_m") ? Math.Max(10.0, Math.Min(2000.0, Number(arguments, "label_range_m"))) : 250.0,
						Filter = Get(arguments, "label_filter") as string,
						MaxLabels = arguments.ContainsKey("max_labels") ? Math.Max(1, Math.Min(300, (int)Number(arguments, "max_labels"))) : 80,
					};
					Map labelMap = val.Map;
					double far = val.ObjectDrawer?.DrawDistanceManager?.DrawDistance ?? 1000.0;
					labeler = (w, h) => LabelProjector.Project(labelMap, view, options, w, h, far);
				}
				FrameCapture.Request request2 = capture.Enqueue(Get(arguments, "path") as string, Get(arguments, "format") as string, arguments.ContainsKey("max_width") ? ((int)Number(arguments, "max_width")) : 1600, labeler);
				response["queued"] = true;
				response["seq"] = request2.Seq;
				response["path"] = request2.Path;
				break;
			}
			case "camera":
			{
				if (patchError != null)
				{
					throw new BridgeException("CAPTURE_FAILED", "Draw hooks unavailable: " + patchError);
				}
				object obj = Get(arguments, "reset");
				bool flag2 = false;
				int num3;
				if (obj is bool)
				{
					flag2 = (bool)obj;
					num3 = 1;
				}
				else
				{
					num3 = 0;
				}
				if (((uint)num3 & (flag2 ? 1u : 0u)) != 0)
				{
					view.Reset();
				}
				else
				{
					view.SetOffset(Opt(arguments, "x_m"), Opt(arguments, "y_m"), Opt(arguments, "z_m"), Opt(arguments, "yaw_deg"), Opt(arguments, "pitch_deg"),
						arguments.ContainsKey("zoom") ? Number(arguments, "zoom") : 1.0);
				}
				viewError = null;
				break;
			}
			case "fcam":
				FreeCamera(arguments, response, val, val2);
				break;
			case "time":
			{
				int ms;
				if (Get(arguments, "time") is string text)
				{
					if (!TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out TimeSpan t) || t < TimeSpan.Zero || t >= TimeSpan.FromDays(1))
					{
						throw new BridgeException("BAD_REQUEST", "time must be HH:MM[:SS]");
					}
					ms = (int)t.TotalMilliseconds;
				}
				else if (arguments.ContainsKey("time_ms"))
				{
					ms = (int)Number(arguments, "time_ms");
				}
				else if (arguments.ContainsKey("delta_s"))
				{
					ms = (int)(timeManager.TimeMilliseconds + Number(arguments, "delta_s") * 1000.0);
				}
				else
				{
					throw new BridgeException("BAD_REQUEST", "Give time (HH:MM[:SS]), time_ms or delta_s");
				}
				if (ms < 0 || ms >= 86400000)
				{
					throw new BridgeException("OUT_OF_RANGE", "time must be within the day (00:00-23:59:59)");
				}
				timeManager.SetTime(ms);
				break;
			}
			case "light":
			{
				MapLight mapLight = LightControl.Find(BveHacker.BveTypes.GetClassInfoOf<MapLight>().OriginalType, val.Map);
				if (Get(arguments, "reset") is bool lr && lr)
				{
					light.Restore(mapLight);
					response["light"] = light.Describe(mapLight);
				}
				else if (arguments.ContainsKey("preset") || arguments.ContainsKey("ambient") || arguments.ContainsKey("diffuse"))
				{
					response["light"] = light.Apply(mapLight, Get(arguments, "preset") as string, Rgb(arguments, "ambient"), Rgb(arguments, "diffuse"));
				}
				else
				{
					response["light"] = light.Describe(mapLight);
				}
				break;
			}
			case "draw_range":
			{
				if (Get(arguments, "reset") is bool dr && dr)
				{
					drawRange.Reset();
				}
				else if (arguments.ContainsKey("front_m") || arguments.ContainsKey("back_m"))
				{
					double? front = arguments.ContainsKey("front_m") ? Number(arguments, "front_m") : (double?)null;
					double? back = arguments.ContainsKey("back_m") ? Number(arguments, "back_m") : (double?)null;
					if ((front ?? 0) < 0 || (back ?? 0) < 0 || (front ?? 0) > 20000 || (back ?? 0) > 20000)
					{
						throw new BridgeException("OUT_OF_RANGE", "front_m/back_m must be 0-20000 (capped at BVE's draw distance)");
					}
					drawRange.Set(front, back);
				}
				response["draw_range"] = drawRange.Describe(val.ObjectDrawer);
				break;
			}
			case "signals":
			{
				int ahead = arguments.ContainsKey("ahead") ? Math.Max(0, Math.Min(30, (int)Number(arguments, "ahead"))) : 5;
				int[] panelIndexes = null;
				object pi = Get(arguments, "panel_indexes");
				if (pi is System.Collections.IEnumerable list && !(pi is string))
				{
					var tmp = new List<int>();
					foreach (object o in list)
					{
						tmp.Add(Convert.ToInt32(o, CultureInfo.InvariantCulture));
					}
					panelIndexes = tmp.ToArray();
				}
				response["signals"] = SignalQuery.Describe(val, val2, ahead, panelIndexes);
				break;
			}
			case "stations":
				response["stations"] = MapQueries.Stations(val.Map);
				break;
			case "track":
			{
				double at = (arguments.ContainsKey("distance_m") ? Number(arguments, "distance_m") : val2.Location);
				double otherRange = (arguments.ContainsKey("other_range_m") ? Number(arguments, "other_range_m") : 100.0);
				int maxTracks = arguments.ContainsKey("max_tracks") ? Math.Max(1, Math.Min(500, (int)Number(arguments, "max_tracks"))) : 40;
				response["track"] = MapQueries.Track(val.Map, at, val2.Location, otherRange, maxTracks);
				break;
			}
			case "structures":
			{
				double from = (arguments.ContainsKey("from_m") ? Number(arguments, "from_m") : (val2.Location - 25.0));
				double to = (arguments.ContainsKey("to_m") ? Number(arguments, "to_m") : (val2.Location + 200.0));
				int num = (arguments.ContainsKey("limit") ? ((int)Number(arguments, "limit")) : 200);
				if (num < 1 || num > 1000)
				{
					throw new BridgeException("OUT_OF_RANGE", "limit must be 1-1000");
				}
				response["structures"] = MapQueries.Structures(val.Map, from, to, num);
				break;
			}
			default:
				throw new BridgeException("UNSUPPORTED_COMMAND", "Unsupported command: " + command);
			case "status":
				break;
			}
			response["distance_m"] = val2.Location;
			response["speed_kmh"] = val2.Speed * 3.6;
			response["limit_m"] = val2.LimitLocation;
			response["paused"] = (int)timeManager.State == 1;
			response["time_state"] = timeManager.State.ToString();
			response["time_ms"] = timeManager.TimeMilliseconds;
			response["time"] = TimeSpan.FromMilliseconds(timeManager.TimeMilliseconds).ToString("hh\\:mm\\:ss");
			if (light.Preset != null)
			{
				response["light_override"] = light.Preset;
			}
			if (drawRange.Active)
			{
				response["draw_range_override"] = new Dictionary<string, object> { { "front_m", drawRange.Front }, { "back_m", drawRange.Back } };
			}
			if (modelTrial != null && modelTrial.Count > 0)
			{
				response["model_trials"] = modelTrial.Count; // what is on the screen is not only what the scenario has read
			}
			response["camera"] = view.Describe();
			response["lease"] = lease != null && lease.Active ? lease.Describe() : null;
			if (viewError != null)
			{
				response["view_error"] = viewError;
			}
			if (overlayPatchError != null)
			{
				response["overlay_hooks_error"] = overlayPatchError;
			}
			if (lastRestore != null)
			{
				response["last_restore"] = lastRestore;
			}
			response["ok"] = true;
		}
		catch (BridgeException ex)
		{
			response["ok"] = false;
			response["code"] = ex.Code;
			response["error"] = ex.Message;
		}
		catch (Exception ex2)
		{
			response["ok"] = false;
			response["code"] = "INTERNAL";
			response["error"] = ex2.GetType().Name + ": " + ex2.Message;
		}
	}

	private void FreeCamera(Dictionary<string, object> request, Dictionary<string, object> result, Scenario scenario, VehicleLocation loc)
	{
		if (patchError != null)
		{
			throw new BridgeException("CAPTURE_FAILED", "Draw hooks unavailable: " + patchError);
		}
		if (Get(request, "reset") is bool reset && reset)
		{
			view.Reset();
			viewError = null;
			return;
		}
		int modes = (request.ContainsKey("distance_m") ? 1 : 0) + (request.ContainsKey("delta_m") ? 1 : 0) + (request.ContainsKey("station") ? 1 : 0);
		if (modes > 1)
		{
			throw new BridgeException("BAD_REQUEST", "Give at most one of distance_m, delta_m, station");
		}
		bool keep = view.Mode == ViewControl.ViewMode.Free;
		double baseDistance = keep ? view.Distance : loc.Location;
		double distance;
		if (request.ContainsKey("distance_m")) distance = Number(request, "distance_m");
		else if (request.ContainsKey("delta_m")) distance = baseDistance + Number(request, "delta_m");
		else if (request.ContainsKey("station"))
		{
			Dictionary<string, object> station = MapQueries.FindStation(scenario.Map, request["station"]);
			result["station"] = station;
			distance = Convert.ToDouble(station["location_m"]) + (request.ContainsKey("offset_m") ? Number(request, "offset_m") : 0.0);
		}
		else distance = baseDistance;
		if (distance < 0 || distance > loc.LimitLocation)
		{
			throw new BridgeException("OUT_OF_RANGE", "distance must be within 0.." + loc.LimitLocation.ToString("0.###", CultureInfo.InvariantCulture));
		}
		double x = request.ContainsKey("x_m") ? Number(request, "x_m") : (keep ? view.FreeX : 0.0);
		double y = request.ContainsKey("y_m") ? Number(request, "y_m") : (keep ? view.FreeY : 3.0);
		double yaw = request.ContainsKey("yaw_deg") ? Number(request, "yaw_deg") : (keep ? view.YawDeg : 0.0);
		double pitch = request.ContainsKey("pitch_deg") ? Number(request, "pitch_deg") : (keep ? view.PitchDeg : 0.0);
		double zoom = request.ContainsKey("zoom") ? Number(request, "zoom") : (keep ? view.Zoom : 1.0);
		string track = request.ContainsKey("track") ? (Get(request, "track") as string) : (keep ? view.TrackKey : null);
		bool hidePanel = Get(request, "hide_panel") is bool hp ? hp : (!keep || view.HidePanel);
		bool hideOverlays = Get(request, "hide_overlays") is bool ho ? ho : (!keep || view.HideOverlays);

		Action goBack = view.Keep();
		view.SetFree(distance, x, y, track, yaw, pitch, zoom, hidePanel, hideOverlays);
		try
		{
			result["fcam"] = view.Probe(scenario.Map, loc);
		}
		catch (BridgeException)
		{
			goBack();
			throw;
		}
		viewError = null;

		// Structures are only built around the train. Move the train behind the camera when the view would
		// otherwise look into undrawn blocks; move_train=false never moves it.
		bool allowMove = !(Get(request, "move_train") is bool m) || m;
		double heading = ((yaw % 360.0) + 360.0) % 360.0;
		bool lookingBack = heading > 90.0 && heading < 270.0;
		double front = loc.Location + 250.0;
		double back = loc.Location - 25.0;
		bool inRange = distance >= back && distance <= front && (!lookingBack || distance - 150.0 >= back);
		result["train_moved"] = false;
		if (!inRange && allowMove)
		{
			double trainAt = Math.Max(0.0, distance - (lookingBack ? 250.0 : 50.0));
			loc.SetLocation(trainAt, false);
			loc.SetSpeed(0.0);
			result["train_moved"] = true;
			result["train_m"] = trainAt;
			try { result["fcam"] = view.Probe(scenario.Map, loc); } catch (BridgeException) { }
		}
		else if (!inRange)
		{
			result["warning"] = "Camera is outside the train's well-drawn range; structures may be missing";
		}
		result["frame_at_move"] = capture.FrameCount;
	}

	private void Goto(Dictionary<string, object> request, Dictionary<string, object> result, Scenario scenario, VehicleLocation loc)
	{
		if ((request.ContainsKey("distance_m") ? 1 : 0) + (request.ContainsKey("delta_m") ? 1 : 0) + (request.ContainsKey("station") ? 1 : 0) != 1)
		{
			throw new BridgeException("BAD_REQUEST", "Give exactly one of distance_m, delta_m, station");
		}
		double num;
		if (request.ContainsKey("distance_m"))
		{
			num = Number(request, "distance_m");
		}
		else if (request.ContainsKey("delta_m"))
		{
			num = loc.Location + Number(request, "delta_m");
		}
		else
		{
			object obj = (result["station"] = MapQueries.FindStation(scenario.Map, request["station"]));
			num = Convert.ToDouble(((Dictionary<string, object>)obj)["location_m"]) + (request.ContainsKey("offset_m") ? Number(request, "offset_m") : 0.0);
		}
		if (Math.Abs(num) > 10000000.0 || num > (double)loc.LimitLocation)
		{
			throw new BridgeException("OUT_OF_RANGE", "Target " + num.ToString("0.###", CultureInfo.InvariantCulture) + " m is beyond limit_m " + loc.LimitLocation.ToString("0.###", CultureInfo.InvariantCulture));
		}
		loc.SetLocation(num, false);
		object obj2 = Get(request, "stop");
		bool flag = false;
		int num2;
		if (obj2 is bool)
		{
			flag = (bool)obj2;
			num2 = 1;
		}
		else
		{
			num2 = 0;
		}
		if (((uint)num2 & (flag ? 1u : 0u)) != 0)
		{
			loc.SetSpeed(0.0);
		}
		result["requested_m"] = num;
		result["frame_at_move"] = capture.FrameCount;
		if (Math.Abs(loc.Location - num) > 0.5)
		{
			throw new BridgeException("READBACK_MISMATCH", "Position readback differs from target");
		}
	}

	private static int[] Rgb(Dictionary<string, object> request, string name)
	{
		object v = Get(request, name);
		if (v == null)
		{
			return null;
		}
		if (!(v is System.Collections.IEnumerable items) || v is string)
		{
			throw new BridgeException("BAD_REQUEST", name + " must be [r, g, b]");
		}
		var result = new List<int>();
		foreach (object o in items)
		{
			result.Add(Convert.ToInt32(o, CultureInfo.InvariantCulture));
		}
		return result.ToArray();
	}

	private static object Get(Dictionary<string, object> request, string name)
	{
		if (!request.TryGetValue(name, out var value))
		{
			return null;
		}
		return value;
	}

	private static double Opt(Dictionary<string, object> request, string name)
	{
		if (!request.ContainsKey(name))
		{
			return 0.0;
		}
		return Number(request, name);
	}

	private static double Number(Dictionary<string, object> request, string name)
	{
		object obj = Get(request, name);
		if (obj == null || obj is bool || obj is string)
		{
			throw new BridgeException("BAD_REQUEST", "Expected numeric " + name);
		}
		double num = Convert.ToDouble(obj, CultureInfo.InvariantCulture);
		if (double.IsNaN(num) || double.IsInfinity(num))
		{
			throw new BridgeException("BAD_REQUEST", "Non-finite " + name);
		}
		return num;
	}
}
