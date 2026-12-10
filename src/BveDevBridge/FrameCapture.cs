using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using SlimDX.Direct3D9;
using Font = System.Drawing.Font;
using BveTypes.ClassWrappers;

namespace BveDevBridge
{
    /// <summary>
    /// Counts rendered frames and captures the back buffer. Called from a postfix of MainForm.Draw, i.e. after BVE has
    /// composed the whole frame (3D view, cab panel, assistants) and before EndScene/Present.
    /// </summary>
    internal sealed class FrameCapture
    {
        internal sealed class Request
        {
            public int Seq;
            public string Path;
            public bool Jpeg;
            public int MaxWidth;
            /// <summary>Called on the UI thread at capture time with the full back-buffer size; returns labels to draw.</summary>
            public Func<int, int, List<LabelProjector.Label>> Labels;
        }

        public long FrameCount { get; private set; }
        private Request pending;
        private int nextSeq = 1;
        public Dictionary<string, object> Last { get; private set; }

        public bool HasPending => pending != null;

        public Request Enqueue(string path, string format, int maxWidth, Func<int, int, List<LabelProjector.Label>> labels = null)
        {
            if (pending != null) throw new BridgeException(BridgeException.Codes.Busy, "A screenshot is already queued");
            bool jpeg = format == null || format == "jpg" || format == "jpeg";
            if (!jpeg && format != "png") throw new BridgeException(BridgeException.Codes.BadRequest, "format must be jpg or png");
            if (maxWidth < 0 || maxWidth > 8192) throw new BridgeException(BridgeException.Codes.BadRequest, "max_width must be 0-8192 (0 = full size)");
            int seq = nextSeq++;
            if (string.IsNullOrEmpty(path))
            {
                string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "BveDevBridge");
                Directory.CreateDirectory(dir);
                path = System.IO.Path.Combine(dir, string.Format("shot_{0:yyyyMMdd_HHmmss_fff}_{1}.{2}", DateTime.Now, seq, jpeg ? "jpg" : "png"));
            }
            else
            {
                if (!System.IO.Path.IsPathRooted(path)) throw new BridgeException(BridgeException.Codes.BadRequest, "path must be absolute");
                string ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
                if (ext != (jpeg ? ".jpg" : ".png") && !(jpeg && ext == ".jpeg"))
                    throw new BridgeException(BridgeException.Codes.BadRequest, "path extension must match format");
                string dir = System.IO.Path.GetDirectoryName(path);
                if (!Directory.Exists(dir)) throw new BridgeException(BridgeException.Codes.NotFound, "Directory does not exist: " + dir);
            }
            pending = new Request { Seq = seq, Path = path, Jpeg = jpeg, MaxWidth = maxWidth, Labels = labels };
            return pending;
        }

        public void OnFrameDrawn()
        {
            FrameCount++;
            if (pending == null) return;
            Request req = pending;
            pending = null;
            var info = new Dictionary<string, object> { { "seq", req.Seq }, { "path", req.Path }, { "frame", FrameCount }, { "ok", false } };
            try
            {
                using (Bitmap full = GrabBackBuffer())
                {
                    info["source_width"] = full.Width;
                    info["source_height"] = full.Height;
                    List<LabelProjector.Label> labels = null;
                    if (req.Labels != null)
                    {
                        try { labels = req.Labels(full.Width, full.Height); }
                        catch (Exception e) { info["labels_error"] = e.GetType().Name + ": " + e.Message; }
                    }
                    Bitmap output = full;
                    try
                    {
                        if (req.MaxWidth > 0 && full.Width > req.MaxWidth)
                        {
                            int h = (int)Math.Round(full.Height * (double)req.MaxWidth / full.Width);
                            output = new Bitmap(req.MaxWidth, h, PixelFormat.Format24bppRgb);
                            using (Graphics g = Graphics.FromImage(output))
                            {
                                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                                g.DrawImage(full, 0, 0, output.Width, output.Height);
                            }
                        }
                        if (labels != null)
                        {
                            float scale = output.Width / (float)full.Width;
                            if (ReferenceEquals(output, full))
                            {
                                // Draw on a 24-bit copy so text antialiasing has an opaque background.
                                output = new Bitmap(full.Width, full.Height, PixelFormat.Format24bppRgb);
                                using (Graphics g = Graphics.FromImage(output)) g.DrawImage(full, 0, 0, full.Width, full.Height);
                            }
                            LabelProjector.Draw(output, labels, scale);
                            info["labels"] = LabelProjector.Describe(labels, scale);
                        }
                        Save(output, req);
                        info["width"] = output.Width;
                        info["height"] = output.Height;
                    }
                    finally
                    {
                        if (!ReferenceEquals(output, full)) output.Dispose();
                    }
                }
                info["ok"] = true;
            }
            catch (Exception e)
            {
                info["code"] = BridgeException.Codes.Capture;
                info["error"] = e.GetType().Name + ": " + e.Message;
            }
            Last = info;
        }

        /// <summary>Tiles existing images into one contact sheet with a caption under each tile.</summary>
        public static Dictionary<string, object> ContactSheet(IList<string> paths, IList<string> captions, int columns, int tileWidth, string outPath)
        {
            if (paths.Count == 0 || paths.Count > 60) throw new BridgeException(BridgeException.Codes.OutOfRange, "1-60 images per sheet");
            if (columns < 1 || columns > 10) throw new BridgeException(BridgeException.Codes.OutOfRange, "columns must be 1-10");
            if (tileWidth < 120 || tileWidth > 1600) throw new BridgeException(BridgeException.Codes.OutOfRange, "tile_width must be 120-1600");
            var images = new List<Image>();
            try
            {
                foreach (string p in paths)
                {
                    if (!System.IO.Path.IsPathRooted(p) || !File.Exists(p)) throw new BridgeException(BridgeException.Codes.NotFound, "Image not found: " + p);
                    using (var fs = File.OpenRead(p)) images.Add(new Bitmap(Image.FromStream(fs)));
                }
                int tileHeight = (int)Math.Round(tileWidth * images[0].Height / (double)images[0].Width);
                const int captionHeight = 20;
                int rows = (images.Count + columns - 1) / columns;
                int cols = Math.Min(columns, images.Count);
                using (var sheet = new Bitmap(cols * tileWidth, rows * (tileHeight + captionHeight), PixelFormat.Format24bppRgb))
                using (Graphics g = Graphics.FromImage(sheet))
                using (var font = new Font("Meiryo UI", 13f, FontStyle.Bold, GraphicsUnit.Pixel))
                {
                    g.Clear(Color.FromArgb(24, 24, 24));
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                    for (int i = 0; i < images.Count; i++)
                    {
                        int x = (i % columns) * tileWidth, y = (i / columns) * (tileHeight + captionHeight);
                        g.DrawImage(images[i], x, y, tileWidth, tileHeight);
                        string caption = (i + 1) + "  " + (captions != null && i < captions.Count ? captions[i] : "");
                        g.DrawString(caption, font, Brushes.White, x + 4, y + tileHeight + 2);
                    }
                    string dir = System.IO.Path.GetDirectoryName(outPath);
                    if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                    Save(sheet, new Request { Path = outPath, Jpeg = !outPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase) });
                    return new Dictionary<string, object> { { "path", outPath }, { "width", sheet.Width }, { "height", sheet.Height }, { "count", images.Count } };
                }
            }
            finally
            {
                foreach (Image im in images) im.Dispose();
            }
        }

        private static void Save(Bitmap bmp, Request req)
        {
            if (!req.Jpeg)
            {
                bmp.Save(req.Path, ImageFormat.Png);
                return;
            }
            ImageCodecInfo codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
            using (var ps = new EncoderParameters(1))
            {
                ps.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 88L);
                bmp.Save(req.Path, codec, ps);
            }
        }

        private static Bitmap GrabBackBuffer()
        {
            Device device = Direct3DProvider.Instance.Device;
            using (Surface target = device.GetRenderTarget(0))
            {
                SurfaceDescription desc = target.Description;
                if (desc.Format != Format.X8R8G8B8 && desc.Format != Format.A8R8G8B8)
                    throw new NotSupportedException("Back buffer format " + desc.Format + " is not supported");
                using (Surface copy = Surface.CreateOffscreenPlain(device, desc.Width, desc.Height, desc.Format, Pool.SystemMemory))
                {
                    device.GetRenderTargetData(target, copy);
                    var bmp = new Bitmap(desc.Width, desc.Height, PixelFormat.Format32bppRgb);
                    var rect = copy.LockRectangle(LockFlags.ReadOnly);
                    BitmapData bd = bmp.LockBits(new Rectangle(0, 0, desc.Width, desc.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
                    try
                    {
                        int rowBytes = desc.Width * 4;
                        var row = new byte[rowBytes];
                        for (int y = 0; y < desc.Height; y++)
                        {
                            rect.Data.Position = (long)y * rect.Pitch;
                            rect.Data.Read(row, 0, rowBytes);
                            Marshal.Copy(row, 0, bd.Scan0 + y * bd.Stride, rowBytes);
                        }
                    }
                    finally
                    {
                        bmp.UnlockBits(bd);
                        copy.UnlockRectangle();
                    }
                    return bmp;
                }
            }
        }
    }
}
