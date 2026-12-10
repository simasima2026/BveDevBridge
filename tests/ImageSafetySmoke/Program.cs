using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using BveDevBridge;

internal static class Program
{
    private const string Variable = "BVE_DEV_BRIDGE_IMAGE_DIR";
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
    private static void Reject(Action action)
    {
        try { action(); }
        catch (BridgeException) { return; }
        catch (IOException) { return; }
        catch (UnauthorizedAccessException) { return; }
        throw new Exception("Expected operation to be rejected");
    }
    private static void Main(string[] args)
    {
        string workspace = Path.Combine(Path.GetTempPath(), "BveDevBridge-test-" + Guid.NewGuid().ToString("N"));
        string custom = Path.Combine(workspace, "images");
        string mode = args[0];
        try
        {
            if (mode == "default")
            {
                Environment.SetEnvironmentVariable(Variable, null);
                ImageSafety.Initialize();
                var expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BveDevBridge", "images");
                Check(Path.GetDirectoryName(ImageSafety.OutputPath(null, "shot", true)) == expected, "Default directory");
                return;
            }
            if (mode == "invalid")
            {
                Environment.SetEnvironmentVariable(Variable, @"\\server\share\images");
                ImageSafety.Initialize();
                Reject(() => ImageSafety.OutputPath(null, "shot", true));
                return;
            }
            if (mode == "root")
            {
                Environment.SetEnvironmentVariable(Variable, Path.GetPathRoot(workspace));
                ImageSafety.Initialize();
                Reject(() => ImageSafety.OutputPath(null, "shot", true));
                return;
            }
            Directory.CreateDirectory(workspace);
            if (mode == "junction")
            {
                string target = Path.Combine(workspace, "target");
                Directory.CreateDirectory(target);
                using (var process = Process.Start(new ProcessStartInfo("cmd.exe", "/c mklink /J \"" + custom + "\" \"" + target + "\"") { UseShellExecute = false }))
                {
                    process.WaitForExit();
                    Check(process.ExitCode == 0, "Cannot create test junction");
                }
                Environment.SetEnvironmentVariable(Variable, custom);
                ImageSafety.Initialize();
                using var bmp = new Bitmap(8, 8);
                Reject(() => ImageSafety.Save(bmp, ImageSafety.OutputPath(null, "shot", true), true));
                Check(Directory.GetFiles(target).Length == 0, "Junction target received output");
                return;
            }
            Environment.SetEnvironmentVariable(Variable, custom + @"\");
            ImageSafety.Initialize();
            Environment.SetEnvironmentVariable(Variable, Path.Combine(workspace, "other"));
            string shot = ImageSafety.OutputPath(null, "shot", true);
            Check(Path.GetDirectoryName(shot) == custom, "Root must be captured and normalized");
            Reject(() => ImageSafety.OutputPath(Path.Combine(workspace, "escape.jpg"), "shot", true));
            Reject(() => ImageSafety.OutputPath(Path.Combine(custom, @"..\escape.jpg"), "shot", true));
            Reject(() => ImageSafety.OutputPath(Path.Combine(custom, "map.txt"), "diff", true));
            Reject(() => ImageSafety.OutputPath(@"\\server\share\escape.jpg", "shot", true));
            using (var bmp = new Bitmap(8, 8))
            {
                ImageSafety.Save(bmp, shot, true);
                var bytes = File.ReadAllBytes(shot);
                Reject(() => ImageSafety.Save(bmp, shot, true));
                Check(Convert.ToBase64String(bytes) == Convert.ToBase64String(File.ReadAllBytes(shot)), "Existing file changed");
                foreach (var prefix in new[] { "sheet", "diff" })
                {
                    string path = ImageSafety.OutputPath(null, prefix, false);
                    ImageSafety.Save(bmp, path, false);
                    Check(File.Exists(path) && Path.GetDirectoryName(path) == custom, "Wrong image destination");
                }
            }
        }
        finally
        {
            // Remove a junction itself before deleting the isolated test directory.
            if (mode == "junction" && Directory.Exists(custom)) Directory.Delete(custom);
            if (Directory.Exists(workspace)) Directory.Delete(workspace, true);
        }
    }
}
