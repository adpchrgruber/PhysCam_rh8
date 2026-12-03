using System;
using System.Drawing;
using PhysCam.Data;
using PhysCam.Model;
using PhysCam.Views;
using Rhino;
using Rhino.Display;
using Rhino.DocObjects;
using Rhino.Geometry;

namespace PhysCam.Display
{
    /// <summary>
    /// Draws the non-object parts of each camera (frustum, frame rectangle, target line, label) and the
    /// safe-frame overlay in viewports that look through a PhysCam. Nothing drawn here is a document object,
    /// so none of it can end up in a render.
    /// </summary>
    internal sealed class PhysCamConduit : DisplayConduit
    {
        static readonly Color SelectedColor = Color.FromArgb(255, 200, 40);
        static readonly Color FallbackColor = Color.FromArgb(235, 120, 20);
        static readonly Color ClipColor = Color.FromArgb(40, 200, 230);

        /// <summary>
        /// The drawn far plane (and the bounding box) is limited to this multiple of the target distance so that
        /// zoom-extents stays usable with very large far clipping distances.
        /// </summary>
        public const double MaxDisplayedFarFactor = 20.0;

        /// <summary>While true (an image export borrows a view), PhysCam draws nothing and hides every helper.</summary>
        public static bool SuppressOverlays;

        /// <summary>
        /// Near / far clipping distances of a camera: the record's values (which <see cref="ClipPlaneManager"/> turns into
        /// real clipping planes), or with <see cref="CameraRecord.AutoClip"/> the automatic values.
        /// </summary>
        public static void ClipDistances(CameraRecord r, double targetDistance, out double near, out double far)
        {
            if (r.AutoClip)
            {
                CameraSolver.AutoClipDistances(targetDistance, out near, out far);
            }
            else
            {
                near = r.NearClip;
                far = r.FarClip;
            }
        }

        /// <summary>
        /// Distances at which the clipping planes are drawn. The far plane is clamped to
        /// <see cref="MaxDisplayedFarFactor"/> x target distance (never in front of the near plane);
        /// <paramref name="farClamped"/> tells whether that happened.
        /// </summary>
        public static void DisplayedClipDistances(CameraRecord r, double targetDistance, out double near, out double far, out bool farClamped)
        {
            ClipDistances(r, targetDistance, out near, out far);
            double cap = Math.Max(targetDistance * MaxDisplayedFarFactor, near);
            farClamped = far > cap;
            if (farClamped) far = cap;
        }

        static CameraStore StoreOf(RhinoDoc doc)
        {
            return doc == null ? null : PhysCamPlugin.Instance.TryGetStore(doc);
        }

        /// <summary>
        /// Viewports that look through a PhysCam are composition views: no PhysCam helper (glyph, target,
        /// frustum) of any camera is drawn there. Display-only, so document state and undo are untouched.
        /// </summary>
        /// <summary>The paper space of a layout: model-space helpers (frustums) do not belong there.</summary>
        static bool IsPageSpace(RhinoViewport viewport)
        {
            return viewport != null && viewport.ViewportType == ViewportType.PageViewMainViewport;
        }

        static bool IsCameraView(RhinoViewport viewport)
        {
            Guid through;
            return viewport != null && ViewportService.TryGetThrough(viewport.Id, out through);
        }

        /// <summary>True when the viewport's eye point coincides with the camera's position.</summary>
        static bool ViewerAtCamera(RhinoViewport viewport, CameraRecord r)
        {
            if (viewport == null || !viewport.IsPerspectiveProjection) return false;
            double tol = Math.Max(1e-6 * r.TargetDistance, 1e-9);
            return viewport.CameraLocation.DistanceTo(r.Position) <= tol;
        }

        protected override void ObjectCulling(CullObjectEventArgs e)
        {
            if (e.CullObject || !HelperManager.IsHelper(e.RhinoObject)) return;
            if (ClipPlaneManager.IsClipObject(e.RhinoObject)) return;   // hidden anyway; never interfere with clipping
            if (SuppressOverlays) { e.CullObject = true; return; }
            if (IsCameraView(e.Viewport)) { e.CullObject = true; return; }
            // Also hide a camera's own helpers in a normal viewport whose eye sits exactly at that camera.
            Guid id;
            CameraStore store = StoreOf(e.RhinoObject.Document);
            CameraRecord r = store != null && HelperManager.TryGetCameraId(e.RhinoObject, out id) ? store.Find(id) : null;
            if (r != null && ViewerAtCamera(e.Viewport, r)) e.CullObject = true;
        }

        protected override void CalculateBoundingBox(CalculateBoundingBoxEventArgs e)
        {
            CameraStore store = StoreOf(e.RhinoDoc);
            if (store == null || !store.ShowFrustums || store.Cameras.Count == 0) return;
            if (IsCameraView(e.Viewport) || IsPageSpace(e.Viewport)) return;
            Guid through = Guid.Empty;
            BoundingBox box = BoundingBox.Empty;
            foreach (CameraRecord r in store.Cameras)
            {
                if (r.Id == through || !HelperManager.AreHelpersShown(e.RhinoDoc, r)) continue;
                SolvedCamera s = CameraSolver.Solve(r);
                box.Union(s.Location);
                box.Union(r.Target);
                foreach (Point3d p in s.FrameCorners(s.TargetDistance)) box.Union(p);
                if (store.ShowClippingPlanes)
                {
                    double near, far;
                    bool clamped;
                    DisplayedClipDistances(r, s.TargetDistance, out near, out far, out clamped);
                    if (near <= s.TargetDistance * MaxDisplayedFarFactor)
                        foreach (Point3d p in s.FrameCorners(near)) box.Union(p);
                    foreach (Point3d p in s.FrameCorners(far)) box.Union(p);
                }
            }
            if (box.IsValid) e.IncludeBoundingBox(box);
        }

        /// <summary>Viewports whose oblique shear was pushed for the object pass (popped again in PostDrawObjects).</summary>
        readonly System.Collections.Generic.HashSet<Guid> _shearPushed = new System.Collections.Generic.HashSet<Guid>();
        /// <summary>Viewports whose shear was pushed again for the selection-highlight pass (popped in DrawOverlay).</summary>
        readonly System.Collections.Generic.HashSet<Guid> _highlightShearPushed = new System.Collections.Generic.HashSet<Guid>();

        /// <summary>The oblique camera a viewport looks through, or null.</summary>
        static CameraRecord ObliqueCameraOf(RhinoDoc doc, RhinoViewport viewport)
        {
            Guid id;
            if (viewport == null || !ViewportService.TryGetThrough(viewport.Id, out id)) return null;
            CameraStore store = StoreOf(doc);
            CameraRecord r = store == null ? null : store.Find(id);
            return r != null && r.Projection == ProjectionMode.Oblique ? r : null;
        }

        /// <summary>
        /// Oblique projection (cavalier, cabinet, plan oblique). The viewport is a parallel view along the camera axis; the
        /// shear that draws depth at the oblique angle is pushed onto the pipeline's model transform for the objects of
        /// this frame only. The geometry itself is never changed. (The approach follows Obliq by Critical Software Lab.)
        /// </summary>
        protected override void PreDrawObjects(DrawEventArgs e)
        {
            // A frame that ended without DrawOverlay must not leave its highlight shear on the stack.
            if (_highlightShearPushed.Remove(e.Viewport.Id)) e.Display.PopModelTransform();
            CameraRecord r = ObliqueCameraOf(e.RhinoDoc, e.Viewport);
            if (r == null) return;
            Transform shear = CameraSolver.Solve(r).ObliqueShear();
            e.Display.PushModelTransform(shear);
            _shearPushed.Add(e.Viewport.Id);
        }

        protected override void PostDrawObjects(DrawEventArgs e)
        {
            if (_shearPushed.Remove(e.Viewport.Id)) e.Display.PopModelTransform();
            if (SuppressOverlays) return;

            CameraStore store = StoreOf(e.RhinoDoc);
            if (store == null || !store.ShowFrustums || store.Cameras.Count == 0) return;
            if (IsCameraView(e.Viewport) || IsPageSpace(e.Viewport)) return;   // composition view / paper space: no helpers
            Guid through = Guid.Empty;

            Color layerColor = FallbackColor;
            int li = HelperManager.FindLayerIndex(e.RhinoDoc);
            if (li >= 0) layerColor = e.RhinoDoc.Layers[li].Color;

            foreach (CameraRecord r in store.Cameras)
            {
                if (r.Id == through) continue;                       // never draw a frustum into its own view
                if (ViewerAtCamera(e.Viewport, r)) continue;        // a view standing at the camera would only see the near plane
                if (!HelperManager.AreHelpersShown(e.RhinoDoc, r)) continue;

                bool selected = r.Id == store.SelectedCameraId;
                Color color = selected ? SelectedColor : layerColor;
                int thickness = selected ? 2 : 1;

                SolvedCamera s = CameraSolver.Solve(r);
                Point3d[] c = s.FrameCorners(s.TargetDistance);
                Point3d[] c0 = s.IsParallel ? s.FrameCorners(0) : null;   // parallel: a box, not a pyramid
                for (int i = 0; i < 4; i++)
                {
                    e.Display.DrawLine(c0 == null ? s.Location : c0[i], c[i], color, thickness);
                    if (c0 != null) e.Display.DrawLine(c0[i], c0[(i + 1) % 4], Color.FromArgb(120, color), 1);
                    e.Display.DrawLine(c[i], c[(i + 1) % 4], color, thickness);
                }
                // Target line (camera to target helper) and the optical axis when it differs (shift / auto-vertical).
                e.Display.DrawDottedLine(s.Location, r.Target, color);
                Point3d axisEnd = s.Location + s.Forward * s.TargetDistance;
                if (axisEnd.DistanceTo(r.Target) > 1e-6 * Math.Max(1.0, s.TargetDistance))
                    e.Display.DrawLine(s.Location, axisEnd, Color.FromArgb(120, color), 1);
                // Small "up" tick on the top edge of the frame.
                Point3d topMid = (c[2] + c[3]) / 2.0;
                double tick = (c[2].DistanceTo(c[3])) * 0.06;
                e.Display.DrawLine(topMid - s.Right * tick, topMid + s.Up * tick, color, thickness);
                e.Display.DrawLine(topMid + s.Right * tick, topMid + s.Up * tick, color, thickness);

                e.Display.Draw2dText(r.Name, color, c[3], false, 12);

                if (store.ShowClippingPlanes) DrawClippingPlanes(e.Display, r, s, thickness);
            }
        }

        /// <summary>
        /// Near plane as a translucent filled quad plus outline, far plane as outline (dashed when clamped for display),
        /// and thin lines along the frustum edges between the two.
        /// </summary>
        static void DrawClippingPlanes(DisplayPipeline display, CameraRecord r, SolvedCamera s, int thickness)
        {
            double near, far;
            bool clamped;
            DisplayedClipDistances(r, s.TargetDistance, out near, out far, out clamped);
            if (!(near > 0) || !(far > 0) || double.IsInfinity(near) || double.IsInfinity(far)) return;

            Point3d[] n = s.FrameCorners(near);
            Point3d[] f = s.FrameCorners(far);
            display.DrawPolygon(n, Color.FromArgb(45, ClipColor), true);
            for (int i = 0; i < 4; i++)
            {
                display.DrawLine(n[i], n[(i + 1) % 4], ClipColor, thickness);
                if (clamped) display.DrawPatternedLine(f[i], f[(i + 1) % 4], ClipColor, 0x0F0F0F0F, thickness);
                else display.DrawLine(f[i], f[(i + 1) % 4], ClipColor, thickness);
                display.DrawLine(n[i], f[i], Color.FromArgb(110, ClipColor), 1);
            }
            display.Draw2dText("near", ClipColor, n[0], false, 10);
            display.Draw2dText(clamped ? "far (clamped display)" : "far", ClipColor, f[0], false, 10);
        }

        protected override void DrawForeground(DrawEventArgs e)
        {
            // Rhino draws the highlight of selected objects after DrawForeground (verified order: PreDrawObjects,
            // objects, PostDrawObjects, DrawForeground, selected objects, DrawOverlay): shear them too. 2D drawing below
            // is in screen coordinates and not affected by the model transform.
            CameraRecord oblique = ObliqueCameraOf(e.RhinoDoc, e.Viewport);
            if (oblique != null && !_highlightShearPushed.Contains(e.Viewport.Id))
            {
                e.Display.PushModelTransform(CameraSolver.Solve(oblique).ObliqueShear());
                _highlightShearPushed.Add(e.Viewport.Id);
            }
            if (SuppressOverlays) return;
            CameraStore store = StoreOf(e.RhinoDoc);
            if (store == null || !store.ShowSafeFrame) return;
            Guid through;
            if (!ViewportService.TryGetThrough(e.Viewport.Id, out through)) return;
            CameraRecord r = store.Find(through);
            if (r == null) return;

            Rectangle bounds = e.Viewport.Bounds;
            Rectangle frame = SafeFrameRect(bounds.Width, bounds.Height, r.OutputAspect);
            bool exceeds = frame.Left < 0 || frame.Top < 0 || frame.Right > bounds.Width || frame.Bottom > bounds.Height;

            Color shade = Color.FromArgb(110, 0, 0, 0);
            Color none = Color.FromArgb(0, 0, 0, 0);
            int top = Math.Max(0, frame.Top), bottom = Math.Min(bounds.Height, frame.Bottom);
            int left = Math.Max(0, frame.Left), right = Math.Min(bounds.Width, frame.Right);
            if (top > 0) e.Display.Draw2dRectangle(new Rectangle(0, 0, bounds.Width, top), none, 0, shade);
            if (bottom < bounds.Height) e.Display.Draw2dRectangle(new Rectangle(0, bottom, bounds.Width, bounds.Height - bottom), none, 0, shade);
            if (left > 0) e.Display.Draw2dRectangle(new Rectangle(0, top, left, bottom - top), none, 0, shade);
            if (right < bounds.Width) e.Display.Draw2dRectangle(new Rectangle(right, top, bounds.Width - right, bottom - top), none, 0, shade);

            Color line = Color.FromArgb(255, 200, 40);
            var a = new PointF(left, top);
            var b = new PointF(right - 1, top);
            var c = new PointF(right - 1, bottom - 1);
            var d = new PointF(left, bottom - 1);
            // Edges that lie outside the viewport are drawn dashed-red along the border so the crop is obvious.
            Color cut = Color.FromArgb(230, 70, 60);
            e.Display.Draw2dLine(a, b, frame.Top < 0 ? cut : line, frame.Top < 0 ? 3f : 1.5f);
            e.Display.Draw2dLine(b, c, frame.Right > bounds.Width ? cut : line, frame.Right > bounds.Width ? 3f : 1.5f);
            e.Display.Draw2dLine(c, d, frame.Bottom > bounds.Height ? cut : line, frame.Bottom > bounds.Height ? 3f : 1.5f);
            e.Display.Draw2dLine(d, a, frame.Left < 0 ? cut : line, frame.Left < 0 ? 3f : 1.5f);

            SolvedCamera s = CameraSolver.Solve(r);

            // Composition guides, from the same frame coordinates as the overlay export.
            foreach (GuideSegment seg in CompositionGuides.Segments(s, store.Guides, r.OutputAspect))
            {
                Eto.Drawing.Color ec = ImageExports.GuideColor(seg.Kind);
                Color gc = Color.FromArgb(ec.Ab, ec.Rb, ec.Gb, ec.Bb);
                var p0 = new PointF((float)(frame.Left + seg.U0 * frame.Width), (float)(frame.Bottom - seg.V0 * frame.Height));
                var p1 = new PointF((float)(frame.Left + seg.U1 * frame.Width), (float)(frame.Bottom - seg.V1 * frame.Height));
                e.Display.Draw2dLine(p0, p1, gc, seg.Kind == GuideSet.Horizon ? 1.5f : 1f);
            }

            string label = ImageExports.InfoText(e.RhinoDoc, r, s);
            if (!s.IsParallel && (Math.Abs(s.EffectiveShiftHPercent) > 0.005 || Math.Abs(s.EffectiveShiftVPercent) > 0.005))
                label += "   shift H " + s.EffectiveShiftHPercent.ToString("+0.##;-0.##;0") + "%  V " + s.EffectiveShiftVPercent.ToString("+0.##;-0.##;0") + "%";
            e.Display.Draw2dText(label, line, new Point2d(left + 8, top + 6), false, 12);
            int noteY = top + 24;
            if (s.RhinoRenderLimitation != null)
            {
                e.Display.Draw2dText(s.RhinoRenderLimitation, cut, new Point2d(left + 8, noteY), false, 12);
                noteY += 18;
            }
            if (exceeds)
                e.Display.Draw2dText("Rendered frame is larger than this viewport (red edges): resize the viewport closer to "
                    + r.OutputWidth + " x " + r.OutputHeight + " to see all of it.", cut, new Point2d(left + 8, noteY), false, 12);
        }

        protected override void DrawOverlay(DrawEventArgs e)
        {
            if (_highlightShearPushed.Remove(e.Viewport.Id)) e.Display.PopModelTransform();
        }

        /// <summary>
        /// The rendered frame in viewport pixels: Rhino squares the view on its shorter side and extends the output's
        /// long side (see <see cref="CameraSolver.RenderRegion"/>). It can extend beyond the viewport.
        /// </summary>
        public static Rectangle SafeFrameRect(int width, int height, double aspect)
        {
            if (width <= 0 || height <= 0 || !(aspect > 0)) return new Rectangle(0, 0, Math.Max(width, 0), Math.Max(height, 0));
            double l, r, b, t;
            CameraSolver.RenderRegion(0, width, 0, height, aspect, out l, out r, out b, out t);
            return new Rectangle((int)Math.Round(l), (int)Math.Round(height - t), (int)Math.Round(r - l), (int)Math.Round(t - b));
        }
    }
}
