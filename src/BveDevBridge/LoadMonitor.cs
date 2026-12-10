using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;

namespace BveDevBridge
{
    /// <summary>
    /// Reads BVE's "errors while loading" dialog and answers it. After loading, BVE shows the loading form modally
    /// when there are errors and waits for 続行 (Ignore) or 中止 (Cancel). WinForms timers keep running inside that
    /// modal loop, so the bridge can read the list and close the dialog from the UI thread.
    ///
    /// Policy for answering automatically:
    ///   never  - leave the dialog to a person or to an explicit load_dialog command
    ///   known  - continue only if every error was already present in the last accepted load of the same scenario
    ///            (compared by message and file, not line, so edits that shift lines do not count as new)
    ///   always - continue whatever the errors
    /// </summary>
    internal sealed class LoadMonitor
    {
        public const string Never = "never", Known = "known", Always = "always";

        private readonly Dictionary<string, HashSet<string>> accepted = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        private string scenarioPath;
        private string pendingPolicy;
        public string DefaultPolicy { get; private set; } = Never;
        public Dictionary<string, object> LastDecision { get; private set; }

        public static bool IsValidPolicy(string p) => p == Never || p == Known || p == Always;

        public void SetDefaultPolicy(string policy) => DefaultPolicy = policy;

        public void OnOpened(string path, string policyForThisLoad)
        {
            scenarioPath = path ?? "";
            pendingPolicy = policyForThisLoad;
            LastDecision = null;
        }

        public string ActivePolicy => pendingPolicy ?? DefaultPolicy;

        public static bool IsDialogOpen(Form form) => form != null && form.Visible && form.Modal;

        public static List<Dictionary<string, object>> ReadErrors(ListView list)
        {
            var result = new List<Dictionary<string, object>>();
            if (list == null) return result;
            foreach (ListViewItem item in list.Items)
            {
                string Cell(int i) => item.SubItems.Count > i ? item.SubItems[i].Text : "";
                int.TryParse(Cell(3), out int line);
                int.TryParse(Cell(4), out int col);
                result.Add(new Dictionary<string, object>
                {
                    { "index", item.SubItems.Count > 0 ? Cell(0) : "" },
                    { "text", Cell(1) }, { "file", Cell(2) }, { "line", line }, { "column", col },
                });
            }
            return result;
        }

        private static string Key(Dictionary<string, object> e) => (string)e["text"] + "|" + (string)e["file"];

        /// <summary>Errors not present in the last accepted load of this scenario.</summary>
        public List<Dictionary<string, object>> NewErrors(List<Dictionary<string, object>> errors)
        {
            accepted.TryGetValue(scenarioPath ?? "", out HashSet<string> known);
            return errors.Where(e => known == null || !known.Contains(Key(e))).ToList();
        }

        public bool HasBaseline => accepted.ContainsKey(scenarioPath ?? "");

        public void Accept(List<Dictionary<string, object>> errors)
        {
            accepted[scenarioPath ?? ""] = new HashSet<string>(errors.Select(Key));
        }

        /// <summary>Called from the UI thread while the dialog is open. Returns the DialogResult to apply, or null.</summary>
        public DialogResult? Decide(List<Dictionary<string, object>> errors)
        {
            string policy = ActivePolicy;
            if (policy == Never) return null;
            var fresh = NewErrors(errors);
            bool go = policy == Always || (policy == Known && fresh.Count == 0);
            if (!go) return null;
            Record("continue", "auto:" + policy, errors.Count, fresh.Count);
            OnContinued(errors);
            return DialogResult.Ignore;
        }

        public void Record(string action, string by, int errorCount, int newCount)
        {
            LastDecision = new Dictionary<string, object>
            {
                { "action", action }, { "by", by }, { "errors", errorCount }, { "new_errors", newCount },
                { "at", DateTime.Now.ToString("HH:mm:ss") },
            };
        }

        // BveEX raises ScenarioCreated BEFORE BVE shows the load-error dialog, so nothing is accepted here.
        // The errors are remembered and become the baseline only once the load is known to have been continued:
        // an automatic or commanded 続行, a person pressing 続行, or no dialog appearing at all.
        private List<Dictionary<string, object>> createdErrors;
        private DateTime createdAt;
        private bool dialogSeen;
        public bool AwaitingSettle { get; private set; }

        public void OnCreated(List<Dictionary<string, object>> errorsOnForm)
        {
            createdErrors = errorsOnForm ?? new List<Dictionary<string, object>>();
            createdAt = DateTime.UtcNow;
            dialogSeen = false;
            AwaitingSettle = true;
        }

        public void DialogSeen() => dialogSeen = true;

        /// <summary>Called from the UI thread when the dialog is not open. result = the dialog's DialogResult once it closed.</summary>
        public void SettleIfDone(DialogResult closedWith, bool scenarioAlive)
        {
            if (!AwaitingSettle) return;
            if (dialogSeen)
            {
                if (closedWith == DialogResult.Ignore && scenarioAlive)
                {
                    if (LastDecision == null) Record("continue", "person", createdErrors.Count, NewErrors(createdErrors).Count);
                    Finish(true);
                }
                else if (closedWith == DialogResult.Cancel || !scenarioAlive)
                {
                    if (LastDecision == null) Record("abort", "person", createdErrors.Count, NewErrors(createdErrors).Count);
                    Finish(false);
                }
            }
            else if (scenarioAlive && createdErrors.Count == 0)
            {
                Finish(true);
            }
            else if (scenarioAlive && (DateTime.UtcNow - createdAt).TotalSeconds > 3)
            {
                // Errors were listed but no dialog was ever seen open (closed between polls): treat as continued.
                Finish(true);
            }
        }

        public void OnContinued(List<Dictionary<string, object>> errors)
        {
            if (errors != null) createdErrors = errors;
            Finish(true);
        }

        public void OnAborted() => Finish(false);

        private void Finish(bool accept)
        {
            if (accept && createdErrors != null) Accept(createdErrors);
            AwaitingSettle = false;
            pendingPolicy = null;
        }
    }
}
