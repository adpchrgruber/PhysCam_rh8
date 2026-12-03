using System;
using Rhino.Geometry;

namespace PhysCam.Model
{
    public enum SensorPreset
    {
        FullFrame = 0,
        ApsC = 1,
        MediumFormat = 2,
        Custom = 3,
    }

    /// <summary>How the sensor is fitted to the output aspect ratio.</summary>
    public enum GateFit
    {
        /// <summary>Sensor width is the horizontal film gate; height follows the output aspect (V-Ray / Corona convention).</summary>
        Horizontal = 0,
        /// <summary>Sensor height is the vertical film gate; width follows the output aspect.</summary>
        Vertical = 1,
        /// <summary>The output frame is cropped inside the physical sensor (never larger than the sensor).</summary>
        Crop = 2,
    }

    /// <summary>How a camera projects the scene (the "type" of a Blender camera, plus architectural modes).</summary>
    public enum ProjectionMode
    {
        /// <summary>Pinhole perspective; lens shift gives an asymmetric frustum.</summary>
        Perspective = 0,
        /// <summary>Perspective with the camera levelled and verticals kept vertical (auto-verticals; lens shift keeps the framing).</summary>
        TwoPointPerspective = 1,
        /// <summary>Parallel projection along the view direction. The frame is <see cref="CameraRecord.OrthoWidth"/> model units wide.</summary>
        Orthographic = 2,
        /// <summary>Parallel projection onto the film plane with receding lines drawn at an angle (cavalier, cabinet, plan oblique). Viewport preview only.</summary>
        Oblique = 3,
        /// <summary>360 x 180 degree panorama from the camera position. Looking through shows a perspective view for aiming; PhysCamCapture360 writes the image.</summary>
        Equirectangular = 4,
    }

    public enum SyncState
    {
        NotLinked = 0,
        InSync = 1,
        NamedViewMissing = 2,
        NamedViewChangedExternally = 3,
        CameraChanged = 4,
        LinkUnresolved = 5,
    }

    public static class SensorPresets
    {
        public static void GetSize(SensorPreset preset, out double width, out double height)
        {
            switch (preset)
            {
                case SensorPreset.ApsC: width = 23.6; height = 15.7; break;
                case SensorPreset.MediumFormat: width = 43.8; height = 32.9; break;
                default: width = 36.0; height = 24.0; break;
            }
        }

        public static string DisplayName(SensorPreset preset)
        {
            switch (preset)
            {
                case SensorPreset.FullFrame: return "Full Frame (36 x 24)";
                case SensorPreset.ApsC: return "APS-C (23.6 x 15.7)";
                case SensorPreset.MediumFormat: return "Medium Format (43.8 x 32.9)";
                default: return "Custom";
            }
        }
    }

    /// <summary>
    /// Renderer-independent description of what a camera sees: station point, orientation and the
    /// output frame expressed as tangents (frame edges at unit distance along the view direction).
    /// Used to compare a PhysCam with a Rhino Named View regardless of viewport shape.
    /// </summary>
    public struct FramePose
    {
        public bool IsValid;
        public Point3d Location;
        public Vector3d Direction;
        public Vector3d Up;
        /// <summary>Frame edges: tangents for a perspective pose, model-unit offsets for a parallel one.</summary>
        public double Left, Right, Bottom, Top;
        /// <summary>A parallel (orthographic) pose.</summary>
        public bool Parallel;

        static double Len(Vector3d v) { return Math.Sqrt(v.X * v.X + v.Y * v.Y + v.Z * v.Z); }

        /// <summary>Location tolerance used when the caller gives none (model units).</summary>
        public const double DefaultLocationTolerance = 1e-9;

        /// <summary>
        /// True when both poses are valid and equal within tolerance.
        /// <paramref name="locationTolerance"/> is an absolute distance in model units (callers inside Rhino pass a value
        /// derived from the document's absolute tolerance); 0 or less uses <see cref="DefaultLocationTolerance"/>.
        /// It is never tightened below double-precision noise at the coordinate magnitude (1e-12 x |location|), so
        /// far-from-origin (georeferenced) coordinates do not cause false mismatches, but the tolerance no longer grows
        /// to metres there. Directions, up vectors and frame tangents are unitless and compared with 1e-6.
        /// </summary>
        public static bool Approximately(FramePose a, FramePose b, double locationTolerance = 0.0)
        {
            if (!a.IsValid || !b.IsValid || a.Parallel != b.Parallel) return false;
            double tol = locationTolerance > 0 && !double.IsInfinity(locationTolerance) ? locationTolerance : DefaultLocationTolerance;
            double magnitude = Math.Max(Len(a.Location - Point3d.Origin), Len(b.Location - Point3d.Origin));
            tol = Math.Max(tol, 1e-12 * magnitude);
            Vector3d delta = a.Location - b.Location;
            if (a.Parallel)
            {
                // A parallel view looks the same from anywhere along its axis, and Rhino moves a parallel camera back along
                // it to keep the scene in front (verified in 8.37): compare only the offset across the view direction.
                double along = delta.X * a.Direction.X + delta.Y * a.Direction.Y + delta.Z * a.Direction.Z;
                delta = new Vector3d(delta.X - a.Direction.X * along, delta.Y - a.Direction.Y * along, delta.Z - a.Direction.Z * along);
            }
            if (!(Len(delta) <= tol)) return false;
            if (Len(a.Direction - b.Direction) > 1e-6) return false;
            if (Len(a.Up - b.Up) > 1e-6) return false;
            // Parallel frame edges are lengths: compare them relative to the frame size.
            double t = a.Parallel ? 1e-6 * Math.Max(1.0, Math.Max(Math.Abs(a.Right - a.Left), Math.Abs(a.Top - a.Bottom))) : 1e-6;
            return Math.Abs(a.Left - b.Left) < t && Math.Abs(a.Right - b.Right) < t
                && Math.Abs(a.Bottom - b.Bottom) < t && Math.Abs(a.Top - b.Top) < t;
        }
    }

    // (helpers below keep the model free of native RhinoCommon calls so it can be tested outside Rhino)

    /// <summary>
    /// Optional per-camera V-Ray settings. These are only data until a renderer adapter applies them;
    /// see docs/vray-compatibility.md for what is actually mapped and verified.
    /// </summary>
    public sealed class VRayProfile
    {
        public bool Enabled;
        public double FNumber = 8.0;
        public double ShutterSpeed = 200.0;   // 1/s
        public double Iso = 100.0;
        public bool DepthOfField;
        public bool FocusOnTarget = true;
        public bool ApplyOnActivate;

        public VRayProfile Clone() { return (VRayProfile)MemberwiseClone(); }
    }

    /// <summary>The persistent PhysCam camera record. This is the source of truth; helpers and views derive from it.</summary>
    public sealed class CameraRecord
    {
        public Guid Id = Guid.NewGuid();
        public string Name = "PhysCam";

        // Station
        public Point3d Position = new Point3d(0, -10, 1.6);
        public Point3d Target = new Point3d(0, 0, 1.6);
        /// <summary>Reference "up" axis. World Z by default; also the vertical axis used by auto-verticals.</summary>
        public Vector3d UpVector = Vector3d.ZAxis;
        public double RollDegrees;

        // Lens
        public double FocalLength = 35.0;
        public SensorPreset SensorPreset = SensorPreset.FullFrame;
        public double SensorWidth = 36.0;
        public double SensorHeight = 24.0;
        public GateFit GateFit = GateFit.Horizontal;
        /// <summary>Lens shift as a percentage of the effective frame width / height. Positive = right / up.</summary>
        public double ShiftHPercent;
        public double ShiftVPercent;

        // Projection
        public ProjectionMode Projection = ProjectionMode.Perspective;
        /// <summary>Frame width in model units for parallel projections (Orthographic, Oblique). Like Blender's ortho scale.</summary>
        public double OrthoWidth = 10.0;
        /// <summary>Oblique: direction (degrees, counter-clockwise from the frame's right) in which depth away from the camera is drawn.</summary>
        public double ObliqueAngle = 45.0;
        /// <summary>Oblique: drawn length of one unit of depth (1 = cavalier, 0.5 = cabinet).</summary>
        public double ObliqueDepth = 0.5;

        /// <summary>Auto-verticals, i.e. <see cref="ProjectionMode.TwoPointPerspective"/>. Setting it switches between that and plain perspective.</summary>
        public bool AutoVertical
        {
            get { return Projection == ProjectionMode.TwoPointPerspective; }
            set
            {
                if (value) Projection = ProjectionMode.TwoPointPerspective;
                else if (Projection == ProjectionMode.TwoPointPerspective) Projection = ProjectionMode.Perspective;
            }
        }

        /// <summary>True for the parallel projections (Orthographic, Oblique).</summary>
        public bool IsParallel
        {
            get { return Projection == ProjectionMode.Orthographic || Projection == ProjectionMode.Oblique; }
        }

        // Eye height
        public HeightReference HeightReference = HeightReference.World;
        /// <summary>When set, every change keeps the eye height at <see cref="LockedHeight"/> above the reference.</summary>
        public bool HeightLock;
        public double LockedHeight = 1.6;

        // Output
        public int OutputWidth = 1920;
        public int OutputHeight = 1080;
        public bool LockAspect = true;

        // Clipping. Manual values become real clipping planes in camera views and renders (Display/ClipPlaneManager).
        public bool AutoClip = true;
        public double NearClip = 0.1;
        public double FarClip = 10000.0;

        // Model-space helpers
        public bool HelpersVisible = true;
        public Guid GlyphObjectId = Guid.Empty;
        public Guid TargetObjectId = Guid.Empty;

        // Named View link
        public string LinkedViewName;
        public Guid LinkedViewId = Guid.Empty;
        public FramePose SyncedCameraPose;
        public FramePose SyncedViewPose;

        public VRayProfile VRay = new VRayProfile();

        public double OutputAspect
        {
            get { return OutputHeight > 0 ? (double)OutputWidth / OutputHeight : 1.0; }
        }

        public bool IsLinked
        {
            get { return !string.IsNullOrEmpty(LinkedViewName) || LinkedViewId != Guid.Empty; }
        }

        public double TargetDistance
        {
            get { Vector3d d = Target - Position; return Math.Sqrt(d.X * d.X + d.Y * d.Y + d.Z * d.Z); }
        }

        public void ApplySensorPreset(SensorPreset preset)
        {
            SensorPreset = preset;
            if (preset == SensorPreset.Custom) return;
            double w, h;
            SensorPresets.GetSize(preset, out w, out h);
            SensorWidth = w;
            SensorHeight = h;
        }

        /// <summary>Deep copy with a new identity and no helpers / link.</summary>
        public CameraRecord CloneAsNew(string newName)
        {
            var c = (CameraRecord)MemberwiseClone();
            c.Id = Guid.NewGuid();
            c.Name = newName;
            c.GlyphObjectId = Guid.Empty;
            c.TargetObjectId = Guid.Empty;
            c.LinkedViewName = null;
            c.LinkedViewId = Guid.Empty;
            c.SyncedCameraPose = default(FramePose);
            c.SyncedViewPose = default(FramePose);
            c.VRay = VRay.Clone();
            return c;
        }

        /// <summary>Clamp values into a range the solver can always handle.</summary>
        public void Sanitize()
        {
            if (string.IsNullOrWhiteSpace(Name)) Name = "PhysCam";
            FocalLength = Clamp(FocalLength, 1.0, 5000.0);
            SensorWidth = Clamp(SensorWidth, 1.0, 1000.0);
            SensorHeight = Clamp(SensorHeight, 1.0, 1000.0);
            ShiftHPercent = Clamp(ShiftHPercent, -300.0, 300.0);
            ShiftVPercent = Clamp(ShiftVPercent, -300.0, 300.0);
            OutputWidth = Math.Max(16, Math.Min(65536, OutputWidth));
            OutputHeight = Math.Max(16, Math.Min(65536, OutputHeight));
            if (!Enum.IsDefined(typeof(ProjectionMode), Projection)) Projection = ProjectionMode.Perspective;
            if (!Enum.IsDefined(typeof(HeightReference), HeightReference)) HeightReference = HeightReference.World;
            OrthoWidth = Clamp(OrthoWidth, 1e-6, 1e12);
            ObliqueAngle = double.IsNaN(ObliqueAngle) || double.IsInfinity(ObliqueAngle) ? 45.0 : ObliqueAngle;
            ObliqueDepth = Clamp(ObliqueDepth, 0.0, 10.0);
            if (double.IsNaN(LockedHeight) || double.IsInfinity(LockedHeight)) { LockedHeight = 1.6; HeightLock = false; }
            if (!(NearClip > 0)) NearClip = 0.1;
            if (!(FarClip > NearClip)) FarClip = NearClip * 1000.0;
            if (!Finite(UpVector.X, UpVector.Y, UpVector.Z) || Math.Abs(UpVector.X) + Math.Abs(UpVector.Y) + Math.Abs(UpVector.Z) < 1e-12) UpVector = new Vector3d(0, 0, 1);
            if (!Finite(Position.X, Position.Y, Position.Z)) Position = new Point3d(0, 0, 0);
            if (!Finite(Target.X, Target.Y, Target.Z) || TargetDistance < 1e-9) Target = Position + new Vector3d(0, 1, 0);
            if (double.IsNaN(RollDegrees) || double.IsInfinity(RollDegrees)) RollDegrees = 0;
            if (VRay == null) VRay = new VRayProfile();
        }

        static bool Finite(double x, double y, double z)
        {
            return !(double.IsNaN(x) || double.IsInfinity(x) || double.IsNaN(y) || double.IsInfinity(y) || double.IsNaN(z) || double.IsInfinity(z));
        }

        static double Clamp(double v, double lo, double hi)
        {
            if (double.IsNaN(v)) return lo;
            return v < lo ? lo : (v > hi ? hi : v);
        }
    }
}
