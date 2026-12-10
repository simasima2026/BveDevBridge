using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace BveDevBridge
{
    internal static class ImageSafety
    {
        internal const long MaxPixels = 16_000_000;
        internal const long MaxSheetInputPixels = 32_000_000;
        internal const long MaxInputBytes = 32 * 1024 * 1024;

        // Snapshot process-local configuration before accepting UDP requests.
        private static readonly string configuredRoot;
        private static readonly string defaultRoot;
        static ImageSafety()
        {
            configuredRoot = Environment.GetEnvironmentVariable("BVE_DEV_BRIDGE_IMAGE_DIR");
            defaultRoot = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        }

        internal static void Initialize() { }
        internal static void CheckSize(int width, int height, long limit = MaxPixels)
        {
            if (width <= 0 || height <= 0 || width > 8192 || height > 8192 || (long)width * height > limit)
                throw new BridgeException("OUT_OF_RANGE", "Image dimensions or pixel count exceed limit");
        }

        private static string LocalPath(string path)
        {
            if (string.IsNullOrEmpty(path) || !Regex.IsMatch(path, @"^[A-Za-z]:\\") ||
                path.IndexOf(':', 2) >= 0 || path.IndexOf('/') >= 0)
                throw new BridgeException("BAD_REQUEST", "Use a local absolute drive path");
            string full = Path.GetFullPath(path);
            if (new DriveInfo(Path.GetPathRoot(full)).DriveType != DriveType.Fixed)
                throw new BridgeException("BAD_REQUEST", "Only fixed local drives are accepted");
            return full;
        }

        private static string Root
        {
            get
            {
                // An invalid explicit setting fails closed; do not silently switch directories.
                string configured = configuredRoot;
                if (string.IsNullOrEmpty(configured))
                {
                    if (string.IsNullOrEmpty(defaultRoot))
                        throw new BridgeException("BAD_REQUEST", "LocalApplicationData is unavailable");
                    configured = Path.Combine(defaultRoot, "BveDevBridge", "images");
                }
                string full = LocalPath(configured);
                if (string.Equals(full.TrimEnd('\\'), Path.GetPathRoot(full).TrimEnd('\\'),
                    StringComparison.OrdinalIgnoreCase))
                    throw new BridgeException("BAD_REQUEST", "Choose a dedicated image directory, not a drive root");
                return full.TrimEnd('\\');
            }
        }

        internal static string OutputPath(string requested, string prefix, bool jpeg)
        {
            string root = Root;
            string path = string.IsNullOrEmpty(requested)
                ? Path.Combine(root, prefix + "_" + Guid.NewGuid().ToString("N") + (jpeg ? ".jpg" : ".png"))
                : LocalPath(requested);
            string name = Path.GetFileName(path);
            if (!string.Equals(Path.GetDirectoryName(path), root, StringComparison.OrdinalIgnoreCase) ||
                !Regex.IsMatch(name, @"^[A-Za-z0-9_-]{1,100}\.(jpg|jpeg|png)$", RegexOptions.IgnoreCase) ||
                (jpeg ? !Regex.IsMatch(name, @"\.jpe?g$", RegexOptions.IgnoreCase)
                      : !name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) ||
                Regex.IsMatch(Path.GetFileNameWithoutExtension(name), @"^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])$", RegexOptions.IgnoreCase))
                throw new BridgeException("BAD_REQUEST", "Output must be a new image directly inside the BveDevBridge images directory");
            return path;
        }

        // Keep ancestor directories open without write/delete sharing until I/O finishes.
        // OPEN_REPARSE_POINT prevents following a junction at the component being checked.
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security,
            uint disposition, uint flags, IntPtr template);
        [StructLayout(LayoutKind.Sequential)]
        private struct FileInfoNative
        {
            public uint Attributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
            public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfoNative info);

        private static List<SafeFileHandle> LockDirectory(string directory, bool create)
        {
            var handles = new List<SafeFileHandle>();
            try
            {
                string current = Path.GetPathRoot(directory);
                var components = directory.Substring(current.Length).Split(new[] {'\\'}, StringSplitOptions.RemoveEmptyEntries);
                for (int i = -1; i < components.Length; i++)
                {
                    if (i >= 0)
                    {
                        current = Path.Combine(current, components[i]);
                        if (create && !Directory.Exists(current))
                            Directory.CreateDirectory(current);
                    }
                    var handle = CreateFile(current, 0x80, 1, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
                    handles.Add(handle);
                    if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) ||
                        (info.Attributes & 0x400) != 0 || (info.Attributes & 0x10) == 0)
                        throw new BridgeException("BAD_REQUEST", "Directory is inaccessible or a reparse point");
                }
                return handles;
            }
            catch
            {
                foreach (var h in handles) h.Dispose();
                throw;
            }
        }

        internal static void Save(Bitmap bitmap, string path, bool jpeg)
        {
            path = OutputPath(path, "image", jpeg);
            CheckSize(bitmap.Width, bitmap.Height);
            var handles = LockDirectory(Path.GetDirectoryName(path), true);
            try
            {
                // CREATE_NEW rejects existing files, including hard links and symlinks.
                using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    if (jpeg)
                    {
                        var codec = Array.Find(ImageCodecInfo.GetImageEncoders(), c => c.FormatID == ImageFormat.Jpeg.Guid);
                        using (var options = new EncoderParameters(1))
                        {
                            options.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 88L);
                            bitmap.Save(stream, codec, options);
                        }
                    }
                    else bitmap.Save(stream, ImageFormat.Png);
                }
            }
            finally { foreach (var h in handles) h.Dispose(); }
        }

        internal static Bitmap Read(string path, ref long remainingPixels)
        {
            path = LocalPath(path);
            var handles = LockDirectory(Path.GetDirectoryName(path), false);
            try
            {
                using (var file = CreateFile(path, 0x80000000, 1, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero))
                {
                    if (file.IsInvalid || !GetFileInformationByHandle(file, out var info) ||
                        (info.Attributes & (0x400 | 0x10)) != 0)
                        throw new BridgeException("BAD_REQUEST", "Input is inaccessible or not a regular image");
                    using (var stream = new FileStream(file, FileAccess.Read))
                    {
                        if (stream.Length > MaxInputBytes) throw new BridgeException("OUT_OF_RANGE", "Image file too large");
                        using (var image = Image.FromStream(stream, false, false))
                        {
                            CheckSize(image.Width, image.Height, Math.Min(MaxPixels, remainingPixels));
                            remainingPixels -= (long)image.Width * image.Height;
                            var bitmap = new Bitmap(image.Width, image.Height, PixelFormat.Format24bppRgb);
                            try
                            {
                                using (var g = Graphics.FromImage(bitmap)) g.DrawImage(image, 0, 0, image.Width, image.Height);
                                return bitmap;
                            }
                            catch { bitmap.Dispose(); throw; }
                        }
                    }
                }
            }
            finally { foreach (var h in handles) h.Dispose(); }
        }
    }
}
