using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace BveDevBridge.AutoRun
{
    /// <summary>Reads the message box that keeps BVE from going on. It is never answered here.</summary>
    internal static class Dialogs
    {
        private delegate bool Visit(IntPtr window, IntPtr state);

        /// <summary>Title and texts of the windows that BVE's main window is waiting for, or null when it is waiting for none.</summary>
        public static string Describe(IntPtr main)
        {
            if (IsWindowEnabled(main)) return null;
            var found = new List<string>();
            Visit child = (w, _) => { Add(found, w); return found.Count < 20; };
            Visit top = (w, _) =>
            {
                if (w == main || !IsWindowVisible(w) || !IsWindowEnabled(w)) return true;
                Add(found, w);
                EnumChildWindows(w, child, IntPtr.Zero);
                return found.Count < 20;
            };
            EnumThreadWindows(GetCurrentThreadId(), top, IntPtr.Zero);
            string text = string.Join(" | ", found);
            return found.Count == 0 ? "BVE's window is waiting for something else" : text.Length > 600 ? text.Substring(0, 600) : text;
        }

        private static void Add(List<string> found, IntPtr window)
        {
            var text = new StringBuilder(512);
            if (GetWindowTextW(window, text, text.Capacity) > 0) found.Add(text.ToString().Replace("\r", "").Replace("\n", " "));
        }

        [DllImport("user32")] private static extern bool IsWindowEnabled(IntPtr window);
        [DllImport("user32")] private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32")] private static extern bool EnumThreadWindows(uint thread, Visit visit, IntPtr state);
        [DllImport("user32")] private static extern bool EnumChildWindows(IntPtr parent, Visit visit, IntPtr state);
        [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(IntPtr window, StringBuilder text, int length);
        [DllImport("kernel32")] private static extern uint GetCurrentThreadId();
    }
}
