using System;
using System.Collections.Generic;
using System.Drawing;
using SlimDX;
using BveTypes.ClassWrappers;

namespace BveDevBridge
{
    /// <summary>
    /// Inspection views. BVE rebuilds the cab camera every frame, so every change here is applied only while
    /// ObjectDrawer.Draw runs (prefix) and undone right after (postfix); BVE's own state is never left modified.
    ///
    /// Offset mode (bve_camera): offset from the current cab view; x right, y up, z forward [m]; yaw right-positive,
    ///   pitch down-positive [deg].
    /// Free mode (bve_fcam): camera placed on the own track at distance_m, x_m right / y_m up from the rail
    ///   (optionally from another track's position), yaw relative to the track direction there. Independent of the
    ///   cab view; the cab panel and assistant overlays can be hidden.
    /// Zoom (both modes) narrows the 3D field of view (zoom 2 = twice the magnification).
    /// </summary>
    internal sealed class ViewControl
    {
        private const double Deg = Math.PI / 180;

        public enum ViewMode { Cab, Offset, Free }

        public ViewMode Mode { get; private set; } = ViewMode.Cab;

        // Offset mode
        public double X, Y, Z;
        // Free mode
        public double Distance, FreeX, FreeY;
        public string TrackKey;
        // Shared
        public double YawDeg, PitchDeg, Zoom = 1;
        public bool HidePanel = true, HideOverlays = true;

        public bool Active => Mode != ViewMode.Cab || Zoom != 1;
        public bool SuppressPanel => Mode == ViewMode.Free && HidePanel;
        public bool SuppressOverlays => Mode == ViewMode.Free && HideOverlays;

        // Diagnostics of the last applied free view
        private bool? transformIsInverted;
        private Dictionary<string, object> lastFree;

        private bool hasSaved;
        private Matrix savedTransform;
        private RectangleF savedPlane;

        public void SetOffset(double x, double y, double z, double yawDeg, double pitchDeg, double zoom)
        {
            CheckCommon(yawDeg, pitchDeg, zoom);
            if (Math.Abs(x) > 5000 || Math.Abs(y) > 5000 || Math.Abs(z) > 5000)
                throw new BridgeException(BridgeException.Codes.OutOfRange, "Camera offset must be within 5000 m on each axis");
            X = x; Y = y; Z = z; YawDeg = yawDeg; PitchDeg = pitchDeg; Zoom = zoom;
            Mode = (x == 0 && y == 0 && z == 0 && yawDeg == 0 && pitchDeg == 0) ? ViewMode.Cab : ViewMode.Offset;
        }

        public void SetFree(double distance, double x, double y, string trackKey, double yawDeg, double pitchDeg, double zoom,
            bool hidePanel, bool hideOverlays)
        {
            CheckCommon(yawDeg, pitchDeg, zoom);
            if (Math.Abs(x) > 5000 || Math.Abs(y) > 5000)
                throw new BridgeException(BridgeException.Codes.OutOfRange, "x_m and y_m must be within 5000 m");
            Distance = distance; FreeX = x; FreeY = y; TrackKey = string.IsNullOrEmpty(trackKey) ? null : trackKey;
            YawDeg = yawDeg; PitchDeg = pitchDeg; Zoom = zoom; HidePanel = hidePanel; HideOverlays = hideOverlays;
            Mode = ViewMode.Free;
            lastFree = null;
        }

        /// <summary>Remembers the current view; call the result to go back to it.</summary>
        public Action Keep()
        {
            ViewMode mode = Mode;
            double x = X, y = Y, z = Z, yaw = YawDeg, pitch = PitchDeg, zoom = Zoom, distance = Distance, freeX = FreeX, freeY = FreeY;
            string track = TrackKey;
            bool panel = HidePanel, overlays = HideOverlays;
            return () =>
            {
                Mode = mode;
                X = x; Y = y; Z = z; YawDeg = yaw; PitchDeg = pitch; Zoom = zoom; Distance = distance; FreeX = freeX; FreeY = freeY;
                TrackKey = track; HidePanel = panel; HideOverlays = overlays;
                lastFree = null;
            };
        }

        public void Reset()
        {
            Mode = ViewMode.Cab;
            X = Y = Z = YawDeg = PitchDeg = Distance = FreeX = FreeY = 0;
            Zoom = 1; TrackKey = null; HidePanel = HideOverlays = true;
            lastFree = null;
        }

        private static void CheckCommon(double yawDeg, double pitchDeg, double zoom)
        {
            if (Math.Abs(pitchDeg) > 90) throw new BridgeException(BridgeException.Codes.OutOfRange, "pitch_deg must be within -90..90");
            if (Math.Abs(yawDeg) > 360) throw new BridgeException(BridgeException.Codes.OutOfRange, "yaw_deg must be within -360..360");
            if (!(zoom >= 0.25 && zoom <= 50)) throw new BridgeException(BridgeException.Codes.OutOfRange, "zoom must be within 0.25..50");
        }

        public Dictionary<string, object> Describe()
        {
            var d = new Dictionary<string, object>
            {
                { "mode", Mode.ToString().ToLowerInvariant() },
                { "active", Active },
                { "zoom", Zoom },
                { "yaw_deg", YawDeg }, { "pitch_deg", PitchDeg },
            };
            if (Mode == ViewMode.Offset)
            {
                d["x_m"] = X; d["y_m"] = Y; d["z_m"] = Z;
            }
            else if (Mode == ViewMode.Free)
            {
                d["distance_m"] = Distance; d["x_m"] = FreeX; d["y_m"] = FreeY; d["track"] = TrackKey;
                d["hide_panel"] = HidePanel; d["hide_overlays"] = HideOverlays;
                if (lastFree != null) d["applied"] = lastFree;
            }
            return d;
        }

        /// <summary>Validates the free view against the loaded map and returns where the camera stands.</summary>
        public Dictionary<string, object> Probe(Map map, VehicleLocation loc)
        {
            var info = new Dictionary<string, object>();
            double ox = 0, oy = 0;
            if (TrackKey != null)
            {
                Vector3 o = OtherTrackOffset(map, TrackKey, Distance);
                ox = o.X; oy = o.Y;
                info["track_offset_m"] = new Dictionary<string, object> { { "x", ox }, { "y", oy } };
            }
            Vector3 p = map.MyTrack.GetPosition(Distance, loc.Location);
            info["camera_from_train_m"] = new Dictionary<string, object> { { "x", p.X + FreeX + ox }, { "y", p.Y + FreeY + oy }, { "z", p.Z } };
            info["track_direction_deg"] = map.MyTrack.GetDirectionAt((int)Math.Floor(Distance)) / Deg;
            return info;
        }

        internal static Vector3 OtherTrackOffset(Map map, string key, double distance)
        {
            if (!map.OtherTracks.TryGetValue(key, out OtherTrack track) || track == null)
                throw new BridgeException(BridgeException.Codes.NotFound, "No other track with key '" + key + "'");
            return track.GetPosition(distance);
        }

        public void BeforeDraw(ObjectDrawer drawer)
        {
            hasSaved = false;
            if (!Active || drawer == null) return;
            CameraLocation camera = drawer.CameraLocation;
            if (camera == null) return;
            savedTransform = camera.TransformFromBlock;
            savedPlane = camera.Plane;
            hasSaved = true;

            if (Mode == ViewMode.Offset)
            {
                // view' = view * inverse(cameraPoseInView) with pose = Rx(pitch) * Ry(yaw) * T(offset) (row vectors).
                Matrix extra = Matrix.Translation((float)-X, (float)-Y, (float)-Z)
                    * Matrix.RotationY((float)(-YawDeg * Deg))
                    * Matrix.RotationX((float)(-PitchDeg * Deg));
                camera.TransformFromBlock = savedTransform * extra;
            }
            else if (Mode == ViewMode.Free)
            {
                camera.TransformFromBlock = FreeView(drawer);
            }

            if (Zoom != 1)
            {
                float k = (float)(1 / Zoom);
                camera.Plane = new RectangleF(savedPlane.Left * k, savedPlane.Top * k, savedPlane.Width * k, savedPlane.Height * k);
            }
        }

        public void AfterDraw(ObjectDrawer drawer)
        {
            if (!hasSaved || drawer == null) return;
            CameraLocation camera = drawer.CameraLocation;
            if (camera == null) return;
            camera.TransformFromBlock = savedTransform;
            camera.Plane = savedPlane;
            hasSaved = false;
        }

        /// <summary>Pose of the own-track frame at <paramref name="distance"/> in the frame of the track at <paramref name="from"/>.</summary>
        public Matrix TrackPose(Map map, double distance, double from)
        {
            Matrix pose = map.MyTrack.GetTransform(distance, from);
            if (transformIsInverted == null && Math.Abs(distance - from) > 1)
            {
                // GetTransform's direction is not documented; decide once by comparing with GetPosition.
                Vector3 expected = map.MyTrack.GetPosition(distance, from);
                Vector3 direct = new Vector3(pose.M41, pose.M42, pose.M43);
                Matrix inv = Matrix.Invert(pose);
                Vector3 inverted = new Vector3(inv.M41, inv.M42, inv.M43);
                transformIsInverted = Vector3.Distance(inverted, expected) < Vector3.Distance(direct, expected);
            }
            return transformIsInverted == true ? Matrix.Invert(pose) : pose;
        }

        // Effective camera of the last 3D frame (after any view change), for projecting labels onto screenshots.
        public Matrix LastView { get; private set; }
        public RectangleF LastPlane { get; private set; }
        public int LastBlockIndex { get; private set; }
        public double LastCameraDistance { get; private set; }
        public bool HasFrame { get; private set; }

        public void RecordFrame(ObjectDrawer drawer)
        {
            if (drawer == null || drawer.CameraLocation == null || drawer.VehicleLocation == null) return;
            LastView = drawer.CameraLocation.TransformFromBlock;
            LastPlane = drawer.CameraLocation.Plane;
            LastBlockIndex = drawer.VehicleLocation.BlockIndex;
            LastCameraDistance = Mode == ViewMode.Free ? Distance : drawer.VehicleLocation.Location;
            HasFrame = true;
        }

        private Matrix FreeView(ObjectDrawer drawer)
        {
            Map map = drawer.Map;
            VehicleLocation loc = drawer.VehicleLocation;
            double blockStart = loc.BlockIndex * 25.0;

            // Pose of the own-track frame at Distance, expressed in the frame of the train's current block.
            Matrix trackPose = TrackPose(map, Distance, blockStart);

            double ox = 0, oy = 0;
            if (TrackKey != null)
            {
                try
                {
                    Vector3 o = OtherTrackOffset(map, TrackKey, Distance);
                    ox = o.X; oy = o.Y;
                }
                catch (BridgeException) { }
            }

            Matrix local = Matrix.RotationX((float)(PitchDeg * Deg))
                * Matrix.RotationY((float)(YawDeg * Deg))
                * Matrix.Translation((float)(FreeX + ox), (float)(FreeY + oy), 0f);
            Matrix pose = local * trackPose;
            lastFree = new Dictionary<string, object>
            {
                { "block_index", loc.BlockIndex },
                { "camera_in_block_m", new Dictionary<string, object> { { "x", pose.M41 }, { "y", pose.M42 }, { "z", pose.M43 } } },
                { "transform_inverted", transformIsInverted },
            };
            return Matrix.Invert(pose);
        }
    }
}
