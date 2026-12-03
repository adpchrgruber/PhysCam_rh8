using System;
using Rhino.Geometry;

namespace PhysCam.Model
{
    /// <summary>The fully resolved projection of a <see cref="CameraRecord"/>.</summary>
    public sealed class SolvedCamera
    {
        public Point3d Location;
        /// <summary>Orthonormal, right-handed: Right = Forward x Up.</summary>
        public Vector3d Forward, Up, Right;
        public double TargetDistance;

        public double FocalLength;
        /// <summary>Effective film gate (mm) after fitting the sensor to the output aspect.</summary>
        public double GateWidth, GateHeight;
        /// <summary>Effective lens shift on the film plane (mm), including auto-vertical compensation.</summary>
        public double ShiftXmm, ShiftYmm;

        /// <summary>
        /// Output frame edges. Perspective: tangents (at unit distance along Forward), asymmetric when shifted.
        /// Parallel (<see cref="IsParallel"/>): offsets from the optical axis in model units.
        /// </summary>
        public double TanLeft, TanRight, TanBottom, TanTop;

        public ProjectionMode Projection;
        /// <summary>Orthographic or Oblique: the frame is the same size at every distance.</summary>
        public bool IsParallel;
        /// <summary>Oblique only: the image offset per unit of depth beyond the target plane (frame right / up components).</summary>
        public Vector3d ObliqueStep;

        public double HorizontalFovDegrees, VerticalFovDegrees;
        public bool AutoVerticalApplied;
        /// <summary>Non-null when something could not be honoured (e.g. auto-vertical while looking straight down).</summary>
        public string Warning;

        public double EffectiveShiftHPercent { get { return 100.0 * ShiftXmm / GateWidth; } }
        public double EffectiveShiftVPercent { get { return 100.0 * ShiftYmm / GateHeight; } }

        /// <summary>The record's vertical reference axis (normalised).</summary>
        public Vector3d UpAxis;

        /// <summary>True when the optical axis is perpendicular to the up axis and the image up is the up axis (no roll, no pitch).</summary>
        public bool IsLevel
        {
            get
            {
                double dot = Forward.X * UpAxis.X + Forward.Y * UpAxis.Y + Forward.Z * UpAxis.Z;
                Vector3d d = Up - UpAxis;
                return Math.Abs(dot) < 1e-7 && Math.Sqrt(d.X * d.X + d.Y * d.Y + d.Z * d.Z) < 1e-7;
            }
        }

        /// <summary>
        /// Whether Rhino Render (Rhino 8, Cycles) reproduces this camera exactly. Measured against RhinoCycles'
        /// ApplyViewChange: it takes the field of view from the larger half-width of the frustum (so any horizontal
        /// asymmetry renders too wide) and inverts vertical frustum asymmetry unless the viewport is a Rhino two-point
        /// perspective, which PhysCam uses for level cameras. Null when the render matches; otherwise the reason.
        /// </summary>
        public string RhinoRenderLimitation
        {
            get
            {
                if (Projection == ProjectionMode.Oblique)
                    return "Oblique is a viewport preview (like Obliq): Rhino Render renders the plain orthographic view. Use ViewCaptureToFile for oblique images.";
                if (Projection == ProjectionMode.Equirectangular)
                    return "Equirectangular: looking through shows a perspective view for aiming. Use PhysCamCapture360 for the panorama.";
                if (IsParallel) return null;
                if (Math.Abs(EffectiveShiftHPercent) > 1e-6)
                    return "Rhino Render does not reproduce horizontal lens shift (it renders a wider view). Other renderers may.";
                if (Math.Abs(EffectiveShiftVPercent) > 1e-6 && !IsLevel)
                    return "Rhino Render only reproduces vertical shift for level cameras (use Auto verticals, or roll 0 with a horizontal aim).";
                return null;
            }
        }

        public FramePose ToPose()
        {
            return new FramePose
            {
                IsValid = true,
                Parallel = IsParallel,
                Location = Location,
                Direction = Forward,
                Up = Up,
                Left = TanLeft, Right = TanRight, Bottom = TanBottom, Top = TanTop,
            };
        }

        /// <summary>Frame corners at <paramref name="distance"/> along Forward: bottom-left, bottom-right, top-right, top-left.</summary>
        public Point3d[] FrameCorners(double distance)
        {
            return new[]
            {
                PointAt(TanLeft, TanBottom, distance),
                PointAt(TanRight, TanBottom, distance),
                PointAt(TanRight, TanTop, distance),
                PointAt(TanLeft, TanTop, distance),
            };
        }

        /// <summary>Point of the frame at (tanX, tanY) at <paramref name="distance"/> along Forward. For parallel projections x / y are model-unit offsets.</summary>
        public Point3d PointAt(double tanX, double tanY, double distance)
        {
            if (IsParallel) return Location + Forward * distance + Right * tanX + Up * tanY;
            return Location + (Forward + Right * tanX + Up * tanY) * distance;
        }

        /// <summary>
        /// Oblique shear as a matrix (row-major 4x4): p' = p + ObliqueStep-vector * ((p - Location) . Forward - TargetDistance).
        /// The target plane stays in place; depth beyond it is drawn along the oblique angle. Identity for other projections.
        /// </summary>
        public Transform ObliqueShear()
        {
            Transform t = Transform.Identity;
            if (Projection != ProjectionMode.Oblique) return t;
            Vector3d w = Right * ObliqueStep.X + Up * ObliqueStep.Y;
            double refDepth = (Location.X * Forward.X + Location.Y * Forward.Y + Location.Z * Forward.Z) + TargetDistance;
            double[] wv = { w.X, w.Y, w.Z };
            double[] fv = { Forward.X, Forward.Y, Forward.Z };
            for (int i = 0; i < 3; i++)
            {
                for (int j = 0; j < 3; j++) t[i, j] = (i == j ? 1.0 : 0.0) + wv[i] * fv[j];
                t[i, 3] = -wv[i] * refDepth;
            }
            return t;
        }

        /// <summary>
        /// The near and far clipping planes, parallel to the film plane at <paramref name="near"/> / <paramref name="far"/>
        /// along Forward. Each plane's normal (Z axis) points to the side that stays visible, which is the convention of
        /// Rhino clipping-plane objects (and of DisplayPipeline.AddClippingPlane): the near plane faces away from the
        /// camera, the far plane faces back towards it.
        /// </summary>
        public void ClipPlanes(double near, double far, out Plane nearPlane, out Plane farPlane)
        {
            // Basis set directly (orthonormal already; the Plane constructors call native code, unavailable in tests).
            nearPlane = MakePlane(Location + Forward * near, -Right, Up, Forward);   // (-Right) x Up = +Forward
            farPlane = MakePlane(Location + Forward * far, Right, Up, -Forward);     //   Right  x Up = -Forward
        }

        static Plane MakePlane(Point3d origin, Vector3d x, Vector3d y, Vector3d z)
        {
            Plane p = Plane.WorldXY;
            p.Origin = origin;
            p.XAxis = x;
            p.YAxis = y;
            p.ZAxis = z;
            return p;
        }
    }

    /// <summary>
    /// All camera mathematics. Pure functions over Rhino value types so they can be unit-tested outside Rhino.
    ///
    /// Conventions
    ///  * Lens shift moves the frame on the film plane; the view direction never rotates. The frustum is asymmetric.
    ///  * Auto-vertical levels the optical axis (perpendicular to the vertical axis) and derives the shift that keeps
    ///    the original centre-of-frame ray in the centre of the frame. This is a shift, not an optical tilt:
    ///    the focus plane stays parallel to the film plane.
    /// </summary>
    public static class CameraSolver
    {
        /// <summary>Auto-vertical is refused when the aim is steeper than this.</summary>
        public const double MaxAutoVerticalPitchDegrees = 80.0;

        /// <summary>
        /// Near / far distances PhysCam reports for automatic clipping (used for the viewport projection it applies
        /// and for the "Show clipping planes" preview). Rhino re-fits a viewport's own near / far to the scene on
        /// every redraw anyway, so automatic clipping never hides anything.
        /// </summary>
        public static void AutoClipDistances(double targetDistance, out double near, out double far)
        {
            near = Math.Max(targetDistance * 0.01, 1e-4);
            far = Math.Max(targetDistance * 100.0, near * 1000.0);
        }

        public static void EffectiveGate(CameraRecord r, out double gateWidth, out double gateHeight)
        {
            EffectiveGate(r.SensorWidth, r.SensorHeight, r.OutputAspect, r.GateFit, out gateWidth, out gateHeight);
        }

        public static void EffectiveGate(double sensorW, double sensorH, double aspect, GateFit fit, out double gateWidth, out double gateHeight)
        {
            if (!(aspect > 0)) aspect = 1.0;
            bool useWidth;
            switch (fit)
            {
                case GateFit.Vertical: useWidth = false; break;
                case GateFit.Crop: useWidth = aspect >= sensorW / sensorH; break;
                default: useWidth = true; break;
            }
            if (useWidth) { gateWidth = sensorW; gateHeight = sensorW / aspect; }
            else { gateHeight = sensorH; gateWidth = sensorH * aspect; }
        }

        /// <summary>Managed normalise (RhinoCommon's Unitize is a native call, which would tie these functions to a running Rhino).</summary>
        public static bool Unit(ref Vector3d v)
        {
            double len = Math.Sqrt(v.X * v.X + v.Y * v.Y + v.Z * v.Z);
            if (!(len > 1e-300) || double.IsInfinity(len)) return false;
            v = new Vector3d(v.X / len, v.Y / len, v.Z / len);
            return true;
        }

        static double Len(Vector3d v) { return Math.Sqrt(v.X * v.X + v.Y * v.Y + v.Z * v.Z); }

        public static double FovDegrees(double gateSize, double focal)
        {
            return 2.0 * Math.Atan(gateSize / (2.0 * focal)) * 180.0 / Math.PI;
        }

        public static double FocalFromFov(double gateSize, double fovDegrees)
        {
            double half = fovDegrees * Math.PI / 360.0;
            return gateSize / (2.0 * Math.Tan(half));
        }

        /// <summary>Unrolled basis for an aim direction and a reference up axis.</summary>
        public static void AimBasis(Vector3d aim, Vector3d upAxis, out Vector3d forward, out Vector3d right, out Vector3d up)
        {
            forward = aim;
            if (!Unit(ref forward)) forward = Vector3d.YAxis;
            Vector3d axis = upAxis;
            if (!Unit(ref axis)) axis = Vector3d.ZAxis;
            right = Vector3d.CrossProduct(forward, axis);
            if (Len(right) < 1e-8)
            {
                // Looking along the up axis: pick a stable fallback reference.
                Vector3d alt = Math.Abs(axis * Vector3d.YAxis) < 0.9 ? Vector3d.YAxis : Vector3d.XAxis;
                right = Vector3d.CrossProduct(forward, alt);
            }
            Unit(ref right);
            up = Vector3d.CrossProduct(right, forward);
            Unit(ref up);
        }

        /// <summary>Roll (degrees) that turns the unrolled basis for <paramref name="forward"/> into one whose up is <paramref name="actualUp"/>.</summary>
        public static double RollFromUp(Vector3d forward, Vector3d upAxis, Vector3d actualUp)
        {
            Vector3d f, r0, u0;
            AimBasis(forward, upAxis, out f, out r0, out u0);
            double roll = Math.Atan2(-(actualUp * r0), actualUp * u0) * 180.0 / Math.PI;
            return Math.Abs(roll) < 1e-9 ? 0.0 : roll;
        }

        public static SolvedCamera Solve(CameraRecord r)
        {
            var s = new SolvedCamera();
            s.Location = r.Position;
            s.FocalLength = r.FocalLength;
            EffectiveGate(r, out s.GateWidth, out s.GateHeight);

            Vector3d aim = r.Target - r.Position;
            s.TargetDistance = Len(aim);
            if (s.TargetDistance < 1e-9) { aim = Vector3d.YAxis; s.TargetDistance = 1.0; }

            Vector3d f, r0, u0;
            AimBasis(aim, r.UpVector, out f, out r0, out u0);
            double roll = r.RollDegrees * Math.PI / 180.0;
            Vector3d right = r0 * Math.Cos(roll) + u0 * Math.Sin(roll);
            Vector3d up = u0 * Math.Cos(roll) - r0 * Math.Sin(roll);

            double sx = r.ShiftHPercent / 100.0 * s.GateWidth;
            double sy = r.ShiftVPercent / 100.0 * s.GateHeight;

            if (r.AutoVertical)
            {
                Vector3d v = r.UpVector;
                if (!Unit(ref v)) v = Vector3d.ZAxis;
                double sinPitch = f * v;
                Vector3d level = f - v * sinPitch;
                double maxSin = Math.Sin(MaxAutoVerticalPitchDegrees * Math.PI / 180.0);
                if (Math.Abs(sinPitch) > maxSin || !Unit(ref level))
                {
                    s.Warning = "Auto-vertical ignored: the camera aims too steeply (more than "
                        + MaxAutoVerticalPitchDegrees.ToString("0") + " degrees from horizontal).";
                }
                else
                {
                    // Centre-of-frame ray of the un-levelled camera, in film-plane millimetres.
                    Vector3d centre = f * s.FocalLength + right * sx + up * sy;
                    Vector3d levelRight = Vector3d.CrossProduct(level, v);
                    Unit(ref levelRight);
                    double depth = centre * level;
                    if (depth <= 1e-9)
                    {
                        s.Warning = "Auto-vertical ignored: the frame centre falls behind the levelled camera.";
                    }
                    else
                    {
                        sx = s.FocalLength * (centre * levelRight) / depth;
                        sy = s.FocalLength * (centre * v) / depth;
                        f = level; right = levelRight; up = v;
                        s.AutoVerticalApplied = true;
                    }
                }
            }

            s.Forward = f; s.Right = right; s.Up = up;
            Vector3d upAxis = r.UpVector;
            if (!Unit(ref upAxis)) upAxis = new Vector3d(0, 0, 1);
            s.UpAxis = upAxis;
            s.ShiftXmm = sx; s.ShiftYmm = sy;
            s.Projection = r.Projection;
            s.IsParallel = r.IsParallel;
            s.HorizontalFovDegrees = FovDegrees(s.GateWidth, s.FocalLength);   // the lens' FOV, also kept for parallel projections
            s.VerticalFovDegrees = FovDegrees(s.GateHeight, s.FocalLength);
            if (s.IsParallel)
            {
                // Frame of OrthoWidth model units at every distance; shift as a fraction of the frame, like perspective.
                double w = r.OrthoWidth, h = r.OrthoWidth / r.OutputAspect;
                double ox = r.ShiftHPercent / 100.0 * w, oy = r.ShiftVPercent / 100.0 * h;
                s.TanLeft = ox - w / 2.0; s.TanRight = ox + w / 2.0;
                s.TanBottom = oy - h / 2.0; s.TanTop = oy + h / 2.0;
                s.ShiftXmm = r.ShiftHPercent / 100.0 * s.GateWidth;
                s.ShiftYmm = r.ShiftVPercent / 100.0 * s.GateHeight;
                if (r.Projection == ProjectionMode.Oblique)
                {
                    double a = r.ObliqueAngle * Math.PI / 180.0;
                    s.ObliqueStep = new Vector3d(Math.Cos(a) * r.ObliqueDepth, Math.Sin(a) * r.ObliqueDepth, 0);
                }
                return s;
            }
            s.TanLeft = (sx - s.GateWidth / 2.0) / s.FocalLength;
            s.TanRight = (sx + s.GateWidth / 2.0) / s.FocalLength;
            s.TanBottom = (sy - s.GateHeight / 2.0) / s.FocalLength;
            s.TanTop = (sy + s.GateHeight / 2.0) / s.FocalLength;
            s.HorizontalFovDegrees = FovDegrees(s.GateWidth, s.FocalLength);
            s.VerticalFovDegrees = FovDegrees(s.GateHeight, s.FocalLength);
            return s;
        }

        /// <summary>
        /// Writes a pose (as read from a viewport or Named View) into a record, keeping its sensor and output settings.
        /// Focal length and manual shift are derived from the frame tangents.
        /// </summary>
        public static void ApplyPose(CameraRecord r, FramePose pose, double targetDistance)
        {
            double gw, gh;
            EffectiveGate(r, out gw, out gh);
            double w = pose.Right - pose.Left;
            double h = pose.Top - pose.Bottom;
            if (!(w > 1e-12) || !(h > 1e-12)) return;

            Vector3d dir = pose.Direction;
            Unit(ref dir);
            if (!(targetDistance > 1e-9)) targetDistance = Math.Max(r.TargetDistance, 1.0);

            r.Position = pose.Location;
            r.Target = pose.Location + dir * targetDistance;
            if (pose.Parallel)
            {
                // Orthographic pose: frame width and shift in model units; keep Oblique if the record already is.
                if (!r.IsParallel) r.Projection = ProjectionMode.Orthographic;
                r.OrthoWidth = w;
                r.ShiftHPercent = Snap(100.0 * ((pose.Left + pose.Right) / 2.0) / w);
                r.ShiftVPercent = Snap(100.0 * ((pose.Bottom + pose.Top) / 2.0) / h);
                r.RollDegrees = RollFromUp(dir, r.UpVector, pose.Up);
                r.Sanitize();
                return;
            }
            if (r.IsParallel) r.Projection = ProjectionMode.Perspective;
            r.FocalLength = gw / w;
            r.ShiftHPercent = Snap(100.0 * ((pose.Left + pose.Right) / 2.0) / w);
            r.ShiftVPercent = Snap(100.0 * ((pose.Bottom + pose.Top) / 2.0) / h);
            r.RollDegrees = RollFromUp(dir, r.UpVector, pose.Up);

            if (r.AutoVertical)
            {
                Vector3d v = r.UpVector; Unit(ref v);
                bool isLevel = Math.Abs(dir * v) < 1e-7 && Len(pose.Up - v) < 1e-7;
                if (!isLevel) r.AutoVertical = false;   // the pose is not a two-point view; keep it exactly as pulled
            }
            r.Sanitize();
        }

        static double Snap(double v) { return Math.Abs(v) < 1e-9 ? 0.0 : v; }

        /// <summary>
        /// The region Rhino renders from a frustum (given as tangents) for an output of <paramref name="outputAspect"/>.
        /// This mirrors Rhino's ON_Viewport::SetFrustumAspect (verified in Rhino 8.37 through ViewportInfo.FrustumAspect):
        /// the frustum is first made square on its SHORTER side, then the long side of the output is extended around
        /// the same centre. So the render is not simply the largest output-aspect rectangle inside the viewport: e.g. a
        /// portrait render from a landscape viewport shows more vertically than the viewport does.
        /// </summary>
        public static void RenderRegion(double left, double right, double bottom, double top, double outputAspect,
            out double l, out double r, out double b, out double t)
        {
            double fw = right - left, fh = top - bottom;
            double cx = (left + right) / 2.0, cy = (bottom + top) / 2.0;
            double m = Math.Min(fw, fh);
            double w, h;
            if (outputAspect >= 1.0) { h = m; w = m * outputAspect; }
            else { w = m; h = m / outputAspect; }
            l = cx - w / 2.0; r = cx + w / 2.0; b = cy - h / 2.0; t = cy + h / 2.0;
        }

        /// <summary>
        /// The viewport frustum (with <paramref name="viewAspect"/>, centred on the camera frame) whose
        /// <see cref="RenderRegion"/> is exactly the camera frame: its shorter side equals the frame's shorter side.
        /// When the viewport is less elongated than the output in the same direction (e.g. a 1.4:1 viewport and a
        /// 16:9 output) the frame is wider than this frustum, i.e. part of the rendered image lies outside the viewport;
        /// <see cref="FrameExceedsView"/> reports that case.
        /// </summary>
        public static void FrustumForFrame(SolvedCamera s, double viewAspect,
            out double l, out double r, out double b, out double t)
        {
            double fw = s.TanRight - s.TanLeft, fh = s.TanTop - s.TanBottom;
            double cx = (s.TanLeft + s.TanRight) / 2.0, cy = (s.TanBottom + s.TanTop) / 2.0;
            double m = Math.Min(fw, fh);
            double w, h;
            if (viewAspect >= 1.0) { h = m; w = m * viewAspect; }
            else { w = m; h = m / viewAspect; }
            l = cx - w / 2.0; r = cx + w / 2.0; b = cy - h / 2.0; t = cy + h / 2.0;
        }

        /// <summary>True when the rendered frame of an output aspect is larger than a view of <paramref name="viewAspect"/> in one direction.</summary>
        public static bool FrameExceedsView(double outputAspect, double viewAspect)
        {
            double l, r, b, t;
            RenderRegion(0, viewAspect, 0, 1, outputAspect, out l, out r, out b, out t);
            const double eps = 1e-9;
            return l < -eps || r > viewAspect + eps || b < -eps || t > 1 + eps;
        }
    }
}
