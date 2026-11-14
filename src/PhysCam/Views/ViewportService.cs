using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using PhysCam.Data;
using PhysCam.Display;
using PhysCam.Model;
using Rhino;
using Rhino.Display;
using Rhino.DocObjects;
using Rhino.Geometry;

namespace PhysCam.Views
{
    /// <summary>
    /// Applies PhysCam projections to Rhino viewports and tracks which viewports currently "look through" a camera.
    ///
    /// The viewport frustum is the camera frame (an asymmetric frustum when the lens is shifted) expanded to the
    /// viewport's aspect ratio around the frame centre. The inscribed output-aspect rectangle of the viewport - which
    /// is what Rhino renders and what the safe-frame overlay shows - is therefore exactly the camera frame.
    /// </summary>
    internal static class ViewportService
    {
        sealed class ThroughState
        {
            public Guid CameraId;
            public uint DocSerial;
            public Size Size;
            public FramePose Applied;   // viewport pose read back right after applying
        }

        static readonly Dictionary<Guid, ThroughState> _through = new Dictionary<Guid, ThroughState>();
        static bool _busy;

        public static bool TryGetThrough(Guid viewportId, out Guid cameraId)
        {
            ThroughState st;
            if (_through.TryGetValue(viewportId, out st)) { cameraId = st.CameraId; return true; }
            cameraId = Guid.Empty;
            return false;
        }

        public static bool IsLookedThrough(Guid cameraId)
        {
            return _through.Values.Any(s => s.CameraId == cameraId);
        }

        public static void Release(Guid viewportId) { Remove(viewportId); }

        public static void ReleaseCamera(Guid cameraId)
        {
            foreach (Guid key in _through.Where(kv => kv.Value.CameraId == cameraId).Select(kv => kv.Key).ToArray())
                Remove(key);
        }

        public static void ReleaseDocument(uint docSerial)
        {
            foreach (Guid key in _through.Where(kv => kv.Value.DocSerial == docSerial).Select(kv => kv.Key).ToArray())
                _through.Remove(key);   // the document is closing: no clipping planes to update
        }

        /// <summary>
        /// Viewports of the document that currently look through the camera (empty when none). The document matters:
        /// viewport ids are saved in the .3dm, so a reopened file or a second copy of it has the same viewport and
        /// camera ids as an entry left from another document.
        /// </summary>
        public static List<Guid> ViewportsThrough(Guid cameraId, uint docSerial)
        {
            return _through.Where(kv => kv.Value.CameraId == cameraId && kv.Value.DocSerial == docSerial).Select(kv => kv.Key).ToList();
        }

        /// <summary>Stops tracking a camera view; its clipping planes are updated on the next idle.</summary>
        static void Remove(Guid viewportId)
        {
            ThroughState st;
            if (!_through.TryGetValue(viewportId, out st)) return;
            _through.Remove(viewportId);
            ClipPlaneManager.MarkDirty(st.DocSerial);
        }

        // ------------------------------------------------------------------ building projections

        /// <summary>Builds a perspective ViewportInfo for the camera, fitted to a view of the given aspect (width / height).</summary>
        public static ViewportInfo BuildViewportInfo(CameraRecord r, SolvedCamera s, double viewAspect, Size screenPort)
        {
            double l, rt, b, t;
            CameraSolver.FrustumForFrame(s, viewAspect, out l, out rt, out b, out t);

            // Rhino re-fits the frustum near / far of a viewport to the scene on every redraw, so these never clip
            // anything (verified). Manual clipping is done with clipping-plane objects (ClipPlaneManager); the
            // projection always uses the automatic distances.
            double near, far;
            CameraSolver.AutoClipDistances(s.TargetDistance, out near, out far);

            var vi = new ViewportInfo();
            vi.ChangeToPerspectiveProjection(s.TargetDistance, false, 50.0);
            vi.SetCameraLocation(s.Location);
            vi.SetCameraDirection(s.Forward * s.TargetDistance);
            vi.SetCameraUp(s.Up);
            vi.UnlockFrustumSymmetry();
            vi.SetFrustum(l * near, rt * near, b * near, t * near, near, far);
            if (screenPort.Width > 0 && screenPort.Height > 0)
                vi.ScreenPort = new Rectangle(0, 0, screenPort.Width, screenPort.Height);
            vi.TargetPoint = s.Location + s.Forward * s.TargetDistance;

            // Level cameras become Rhino two-point perspective views. The frustum stays exactly the same (verified),
            // but Rhino Render then maps vertical lens shift correctly; for a plain perspective view it inverts it.
            if (s.IsLevel)
            {
                var two = new ViewportInfo(vi);
                double l0, r0, b0, t0, n0, f0, l1, r1, b1, t1, n1, f1;
                two.GetFrustum(out l0, out r0, out b0, out t0, out n0, out f0);
                if (two.ChangeToTwoPointPerspectiveProjection(s.TargetDistance, s.Up, two.Camera35mmLensLength)
                    && two.GetFrustum(out l1, out r1, out b1, out t1, out n1, out f1))
                {
                    double tol = 1e-9 * Math.Max(1.0, Math.Abs(f0));
                    bool same = Math.Abs(l1 - l0) < tol && Math.Abs(r1 - r0) < tol && Math.Abs(b1 - b0) < tol && Math.Abs(t1 - t0) < tol
                        && Math.Abs(n1 - n0) < tol && (two.CameraDirection - vi.CameraDirection).Length < 1e-9 * Math.Max(1.0, vi.CameraDirection.Length);
                    if (same) return two;
                }
            }
            return vi;
        }

        /// <summary>Reads the output frame of a viewport projection: the inscribed rectangle with <paramref name="outputAspect"/>.</summary>
        public static FramePose PoseFromViewportInfo(ViewportInfo vi, double outputAspect)
        {
            var pose = new FramePose();
            if (vi == null || !vi.IsValid || !vi.IsPerspectiveProjection) return pose;
            double l, r, b, t, n, f;
            if (!vi.GetFrustum(out l, out r, out b, out t, out n, out f) || !(n > 0)) return pose;
            double il = l / n, ir = r / n, ib = b / n, it = t / n;
            if (outputAspect > 0)
                CameraSolver.RenderRegion(l / n, r / n, b / n, t / n, outputAspect, out il, out ir, out ib, out it);
            pose.Location = vi.CameraLocation;
            Vector3d dir = -vi.CameraZ;   // CameraZ points from the scene towards the camera
            Vector3d up = vi.CameraY;
            if (!dir.Unitize() || !up.Unitize()) return pose;
            pose.Direction = dir;
            pose.Up = up;
            pose.Left = il; pose.Right = ir; pose.Bottom = ib; pose.Top = it;
            pose.IsValid = true;
            return pose;
        }

        /// <summary>The full frustum of a projection as a pose (independent of any output aspect).</summary>
        public static FramePose RawPose(ViewportInfo vi)
        {
            return PoseFromViewportInfo(vi, 0.0);
        }

        /// <summary>
        /// Absolute location tolerance for <see cref="FramePose.Approximately"/> in this document:
        /// 1/100 of the model absolute tolerance, at least 1e-9 model units.
        /// </summary>
        public static double PoseTolerance(RhinoDoc doc)
        {
            double t = doc == null ? 0.0 : doc.ModelAbsoluteTolerance * 1e-2;
            return Math.Max(t, 1e-9);
        }

        /// <summary>Pauses camera-view tracking while a viewport is borrowed for a moment.</summary>
        public static void Suspend(bool on) { _busy = on; }

        static double TargetDistanceOf(ViewportInfo vi, double fallback)
        {
            Point3d tp = vi.TargetPoint;
            if (tp.IsValid)
            {
                double d = (tp - vi.CameraLocation) * (-vi.CameraZ);
                if (d > 1e-6) return d;
            }
            return fallback;
        }

        // ------------------------------------------------------------------ viewport -> camera

        /// <summary>Sets a record from the current projection of a viewport. Returns false for parallel views.</summary>
        public static bool ReadFromViewport(RhinoViewport vp, CameraRecord r)
        {
            if (vp == null || !vp.IsPerspectiveProjection) return false;
            var vi = new ViewportInfo(vp);
            FramePose pose = PoseFromViewportInfo(vi, r.OutputAspect);
            if (!pose.IsValid) return false;
            double dist = vp.CameraLocation.DistanceTo(vp.CameraTarget);
            CameraSolver.ApplyPose(r, pose, dist > 1e-6 ? dist : TargetDistanceOf(vi, r.TargetDistance));
            return true;
        }

        // ------------------------------------------------------------------ camera -> viewport

        /// <summary>Applies the camera to the viewport and starts tracking it as a camera view.</summary>
        public static bool LookThrough(CameraStore store, RhinoView view, CameraRecord r)
        {
            if (view == null) return false;
            RhinoViewport vp = view.ActiveViewport;
            if (!Apply(store, vp, r)) return false;
            view.Redraw();
            return true;
        }

        static bool Apply(CameraStore store, RhinoViewport vp, CameraRecord r)
        {
            Size size = vp.Size;
            if (size.Width <= 0 || size.Height <= 0) return false;
            SolvedCamera s = CameraSolver.Solve(r);
            ViewportInfo vi = BuildViewportInfo(r, s, (double)size.Width / size.Height, size);

            _busy = true;
            try
            {
                if (!vp.SetViewProjection(vi, true)) return false;
            }
            finally { _busy = false; }

            ThroughState previous;
            if (!_through.TryGetValue(vp.Id, out previous) || previous.CameraId != r.Id || previous.DocSerial != store.DocSerial)
            {
                if (previous != null) ClipPlaneManager.MarkDirty(previous.DocSerial);
                ClipPlaneManager.MarkDirty(store.DocSerial);
            }
            _through[vp.Id] = new ThroughState
            {
                CameraId = r.Id,
                DocSerial = store.DocSerial,
                Size = size,
                Applied = PoseFromViewportInfo(new ViewportInfo(vp), r.OutputAspect),
            };
            return true;
        }

        /// <summary>Re-applies a changed camera to every viewport that looks through it.</summary>
        public static void RefreshCamera(CameraStore store, CameraRecord r)
        {
            RhinoDoc doc = store.Document;
            if (doc == null) return;
            foreach (RhinoView view in doc.Views)
            {
                ThroughState st;
                RhinoViewport vp = view.ActiveViewport;
                if (_through.TryGetValue(vp.Id, out st) && st.CameraId == r.Id)
                    Apply(store, vp, r);
            }
        }

        /// <summary>
        /// Called on idle. Keeps camera views fitted when a viewport is resized, and reacts to manual navigation:
        /// either the camera follows (document option) or the viewport simply stops being a camera view.
        /// </summary>
        public static void Tick()
        {
            if (_busy || _through.Count == 0) return;
            foreach (KeyValuePair<Guid, ThroughState> kv in _through.ToArray())
            {
                ThroughState st = kv.Value;
                RhinoDoc doc = RhinoDoc.FromRuntimeSerialNumber(st.DocSerial);
                CameraStore store = doc == null ? null : PhysCamPlugin.Instance.TryGetStore(doc);
                CameraRecord r = store == null ? null : store.Find(st.CameraId);
                RhinoView view = doc == null ? null : doc.Views.FirstOrDefault(v => v.ActiveViewport.Id == kv.Key);
                if (r == null || view == null) { Remove(kv.Key); continue; }

                RhinoViewport vp = view.ActiveViewport;
                if (!vp.IsPerspectiveProjection) { Detach(kv.Key, view); continue; }

                if (vp.Size != st.Size)
                {
                    // Resized: Rhino refits its frustum, so fit the camera frame again.
                    Apply(store, vp, r);
                    view.Redraw();
                    continue;
                }

                FramePose now = PoseFromViewportInfo(new ViewportInfo(vp), r.OutputAspect);
                if (FramePose.Approximately(now, st.Applied, PoseTolerance(doc))) continue;

                // The user navigated (or restored another view) in this viewport.
                if (store.NavigationEditsCamera && now.IsValid)
                {
                    FollowNavigation(r, st.Applied, now);
                    CameraController.Commit(store, r, true);
                }
                else
                {
                    Detach(kv.Key, view);
                }
            }
        }

        static void Detach(Guid viewportId, RhinoView view)
        {
            Remove(viewportId);
            view.Redraw();
        }

        /// <summary>Moves the camera rigidly by the change between two viewport poses. Lens changes are ignored.</summary>
        static void FollowNavigation(CameraRecord r, FramePose before, FramePose now)
        {
            Vector3d r0 = Vector3d.CrossProduct(before.Direction, before.Up);
            Vector3d r1 = Vector3d.CrossProduct(now.Direction, now.Up);
            Vector3d rel = r.Target - r.Position;
            double a = rel * before.Direction, b = rel * r0, c = rel * before.Up;
            SolvedCamera s = CameraSolver.Solve(r);
            double ua = s.Up * before.Direction, ub = s.Up * r0, uc = s.Up * before.Up;

            r.Position = now.Location;
            r.Target = now.Location + now.Direction * a + r1 * b + now.Up * c;
            if (!r.AutoVertical)
            {
                Vector3d newUp = now.Direction * ua + r1 * ub + now.Up * uc;
                r.RollDegrees = CameraSolver.RollFromUp(r.Target - r.Position, r.UpVector, newUp);
            }
            r.Sanitize();
        }
    }
}
