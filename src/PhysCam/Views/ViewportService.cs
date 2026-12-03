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
            /// <summary>The Layout detail whose viewport this is; empty for a model viewport.</summary>
            public Guid DetailId;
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

        /// <summary>True when <paramref name="viewportId"/> is a live model viewport or Layout detail viewport of the document.</summary>
        public static bool IsLiveViewport(RhinoDoc doc, Guid viewportId)
        {
            if (doc == null) return false;
            if (doc.Views.Any(v => v.ActiveViewport.Id == viewportId)) return true;
            ThroughState st;
            if (_through.TryGetValue(viewportId, out st) && st.DetailId != Guid.Empty)
            {
                var detail = doc.Objects.FindId(st.DetailId) as DetailViewObject;
                return detail != null && !detail.IsDeleted;
            }
            return false;
        }

        /// <summary>
        /// Finds the viewport a tracked camera view lives in: a model view, or a Layout detail (then
        /// <paramref name="detail"/> is set). <paramref name="owner"/> is the view to redraw.
        /// </summary>
        static bool TryResolve(RhinoDoc doc, Guid viewportId, ThroughState st, out RhinoViewport vp, out DetailViewObject detail, out RhinoView owner)
        {
            vp = null; detail = null; owner = null;
            if (doc == null) return false;
            if (st.DetailId == Guid.Empty)
            {
                owner = doc.Views.FirstOrDefault(v => v.ActiveViewport.Id == viewportId);
                vp = owner == null ? null : owner.ActiveViewport;
                return vp != null;
            }
            detail = doc.Objects.FindId(st.DetailId) as DetailViewObject;
            if (detail == null || detail.IsDeleted) return false;
            vp = detail.Viewport;
            if (vp == null || vp.Id != viewportId) return false;
            foreach (RhinoPageView page in doc.Views.GetPageViews())
                if (page.GetDetailViews().Any(d => d.Id == st.DetailId)) { owner = page; break; }
            return owner != null;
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

        /// <summary>Builds the camera's ViewportInfo (perspective, two-point or parallel), fitted to a view of the given aspect (width / height).</summary>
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
            if (s.IsParallel)
            {
                // Orthographic / oblique: frame extents are model units. The oblique shear is drawn by PhysCamConduit.
                vi.ChangeToParallelProjection(true);
                vi.SetCameraLocation(s.Location);
                vi.SetCameraDirection(s.Forward * s.TargetDistance);
                vi.SetCameraUp(s.Up);
                vi.UnlockFrustumSymmetry();
                vi.SetFrustum(l, rt, b, t, near, far);
                if (screenPort.Width > 0 && screenPort.Height > 0)
                    vi.ScreenPort = new Rectangle(0, 0, screenPort.Width, screenPort.Height);
                vi.TargetPoint = s.Location + s.Forward * s.TargetDistance;
                return vi;
            }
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
            if (vi == null || !vi.IsValid) return pose;
            bool parallel = vi.IsParallelProjection;
            if (!parallel && !vi.IsPerspectiveProjection) return pose;
            double l, r, b, t, n, f;
            if (!vi.GetFrustum(out l, out r, out b, out t, out n, out f)) return pose;
            double k = 1.0;   // parallel frusta are already in model units
            if (!parallel) { if (!(n > 0)) return pose; k = n; }
            double il = l / k, ir = r / k, ib = b / k, it = t / k;
            if (outputAspect > 0)
                CameraSolver.RenderRegion(l / k, r / k, b / k, t / k, outputAspect, out il, out ir, out ib, out it);
            pose.Parallel = parallel;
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

        /// <summary>Sets a record from the current projection of a viewport. A parallel view gives an orthographic camera.</summary>
        public static bool ReadFromViewport(RhinoViewport vp, CameraRecord r)
        {
            if (vp == null || !(vp.IsPerspectiveProjection || vp.IsParallelProjection)) return false;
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
            if (!Apply(store, vp, r, null)) return false;
            view.Redraw();
            return true;
        }

        /// <summary>
        /// The Layout detail a page view's camera should go to: the active detail (double-clicked into), else the only
        /// selected detail on that page. Null when there is none (the page itself cannot look through a camera).
        /// </summary>
        public static DetailViewObject TargetDetail(RhinoPageView page)
        {
            if (page == null) return null;
            DetailViewObject[] details = page.GetDetailViews() ?? new DetailViewObject[0];
            if (page.ActiveDetailId != Guid.Empty)
            {
                DetailViewObject active = details.FirstOrDefault(d => d.Id == page.ActiveDetailId);
                if (active != null) return active;
            }
            DetailViewObject[] selected = details.Where(d => d.IsSelected(false) > 0).ToArray();
            return selected.Length == 1 ? selected[0] : null;
        }

        /// <summary>Applies the camera to a perspective or parallel Layout detail and tracks it as a camera view.</summary>
        public static bool LookThroughDetail(CameraStore store, RhinoPageView page, DetailViewObject detail, CameraRecord r, out string message)
        {
            message = null;
            if (page == null || detail == null) { message = "Double-click into a detail on the layout, or select one detail, then Look Through."; return false; }
            if (detail.DetailGeometry != null && detail.DetailGeometry.IsProjectionLocked)
            {
                message = "The detail \"" + (detail.Attributes.Name ?? "") + "\" is locked. Unlock it to look through a camera.";
                return false;
            }
            if (!Apply(store, detail.Viewport, r, detail)) { message = "Rhino did not accept the camera projection for this detail."; return false; }
            page.Redraw();
            return true;
        }

        static bool Apply(CameraStore store, RhinoViewport vp, CameraRecord r, DetailViewObject detail)
        {
            if (vp == null) return false;
            Size size = vp.Size;
            if (size.Width <= 0 || size.Height <= 0) return false;
            SolvedCamera s = CameraSolver.Solve(r);
            ViewportInfo vi = BuildViewportInfo(r, s, (double)size.Width / size.Height, size);

            _busy = true;
            try
            {
                if (!vp.SetViewProjection(vi, true)) return false;
                if (detail != null)
                {
                    // A detail keeps its projection only once it is committed to the object.
                    detail.CommitViewportChanges();
                    vp = detail.Viewport;
                }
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
                DetailId = detail == null ? Guid.Empty : detail.Id,
                Size = vp.Size,
                Applied = PoseFromViewportInfo(new ViewportInfo(vp), r.OutputAspect),
            };
            return true;
        }

        /// <summary>Re-applies a changed camera to every viewport that looks through it.</summary>
        public static void RefreshCamera(CameraStore store, CameraRecord r)
        {
            RhinoDoc doc = store.Document;
            if (doc == null) return;
            foreach (KeyValuePair<Guid, ThroughState> kv in _through.ToArray())
            {
                if (kv.Value.CameraId != r.Id || kv.Value.DocSerial != store.DocSerial) continue;
                RhinoViewport vp; DetailViewObject detail; RhinoView owner;
                if (TryResolve(doc, kv.Key, kv.Value, out vp, out detail, out owner)) Apply(store, vp, r, detail);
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
                RhinoViewport vp; DetailViewObject detail; RhinoView view;
                if (r == null || !TryResolve(doc, kv.Key, st, out vp, out detail, out view)) { Remove(kv.Key); continue; }

                // The projection type was changed in the viewport (e.g. to Parallel): no longer this camera's view.
                bool wantParallel = r.IsParallel;
                if (wantParallel ? !vp.IsParallelProjection : !vp.IsPerspectiveProjection) { Detach(kv.Key, view); continue; }

                if (vp.Size != st.Size)
                {
                    // Resized (or, for a detail, the page zoom changed): Rhino refits its frustum, so fit the frame again.
                    Apply(store, vp, r, detail);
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
            if (view != null) view.Redraw();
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

            Point3d location = now.Location;
            if (now.Parallel)
            {
                // Rhino places a parallel camera far back along its axis; keep the camera's own depth instead.
                location += now.Direction * ((r.Position - now.Location) * now.Direction);
            }
            r.Position = location;
            r.Target = location + now.Direction * a + r1 * b + now.Up * c;
            if (!r.AutoVertical)
            {
                Vector3d newUp = now.Direction * ua + r1 * ub + now.Up * uc;
                r.RollDegrees = CameraSolver.RollFromUp(r.Target - r.Position, r.UpVector, newUp);
            }
            r.Sanitize();
        }
    }
}
