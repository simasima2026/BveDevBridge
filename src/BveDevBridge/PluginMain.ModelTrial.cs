using System.Collections.Generic;
using BveDevBridge.Trial;
using BveTypes.ClassWrappers;

namespace BveDevBridge;

/// <summary>The command that shows edited models without reading the scenario again.</summary>
public sealed partial class PluginMain
{
	private ModelTrial modelTrial;

	private bool ModelTrialCommands(string command, Dictionary<string, object> arguments, Dictionary<string, object> response)
	{
		if (command != "model_trial") return false;
		Scenario scenario = LoadedScenario();
		modelTrial ??= new ModelTrial(BveHacker.BveTypes);
		string structure = Get(arguments, "structure") as string, path = Get(arguments, "path") as string;
		switch (Get(arguments, "action") as string)
		{
		case "load":
			response["trial"] = modelTrial.Load(scenario, structure, path, Get(arguments, "file") as string);
			DrawSwap.Visible = true;
			break;
		case "load_changed":
			response["trial"] = modelTrial.LoadChanged(scenario, Within(arguments, "max_seconds", 10, 1, 15));
			DrawSwap.Visible = true;
			break;
		case "hide":
			response["trial"] = modelTrial.Hide(scenario, structure, path);
			DrawSwap.Visible = true;
			break;
		case "show":
			if (!(Get(arguments, "visible") is bool visible)) throw new BridgeException("BAD_REQUEST", "Expected boolean visible");
			DrawSwap.Visible = visible;
			break;
		case "remove":
			response["removed"] = modelTrial.Remove(structure, path);
			break;
		case "list":
			break;
		default:
			throw new BridgeException("BAD_REQUEST", "action must be load, load_changed, hide, show, remove or list");
		}
		response["state"] = modelTrial.List((Get(arguments, "action") as string) == "list" ? 20 : 0);
		response["frame_at_change"] = capture.FrameCount;
		response["ok"] = true;
		return true;
	}
}
