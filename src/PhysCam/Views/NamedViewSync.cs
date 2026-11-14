using System;
using System.Collections.Generic;
using System.Drawing;
using PhysCam.Data;
using PhysCam.Model;
using Rhino;
using Rhino.Display;
using Rhino.DocObjects;

namespace PhysCam.Views
{
    /// <summary>
    /// Link between PhysCam cameras and Rhino Named Views.
    ///
    /// A Named View only stores a viewport projection, so the PhysCam record stays the richer source. The link is
    /// tracked by Named View id (with the name as fallback) plus two snapshots taken at the last sync: the camera
    /// pose and the Named View pose. Comparing the current poses with those snapshots tells which side changed.
    /// Rhino has no dependable "named view modified/renamed" event, so nothing is ever written automatically:
    /// states are evaluated on demand (panel refresh, PhysCamAudit) and every write is an explicit user action.
    /// </summary>
    internal static class NamedViewSync
    {
        public static string Describe(SyncState state)
        {
            switch (state)
            {
                case SyncState.InSync: return "In sync";
                case SyncState.NamedViewMissing: return "Named View missing";
                case SyncState.NamedViewChangedExternally: return "Named View changed externally";
                case SyncState.CameraChanged: return "Camera changed";
                case SyncState.LinkUnresolved: return "Link unresolved";
                default: return "Not linked";
            }
        }

        public static List<string> ViewNames(RhinoDoc doc)
        {
            var names = new List<string>();
            for (int i = 0; i < doc.NamedViews.Count; i++) names.Add(doc.NamedViews[i].Name);
            return names;
        }

        /// <summary>Finds the linked Named View: by id first, then by name. Returns -1 when missing.</summary>
        public static int FindLinked(RhinoDoc doc, CameraRecord r, out bool matchedByNameOnly)
        {
            matchedByNameOnly = false;
            if (r.LinkedViewId != Guid.Empty)
            {
                for (int i = 0; i < doc.NamedViews.Count; i++)
                    if (doc.NamedViews[i].NamedViewId == r.LinkedViewId) return i;
            }
            if (!string.IsNullOrEmpty(r.LinkedViewName))
            {
                int idx = doc.NamedViews.FindByName(r.LinkedViewName);
                if (idx >= 0) { matchedByNameOnly = r.LinkedViewId != Guid.Empty; return idx; }
            }
            return -1;
        }

        public static FramePose ViewPose(RhinoDoc doc, int index, double outputAspect)
        {
            ViewInfo vi = doc.NamedViews[index];
            return ViewportService.PoseFromViewportInfo(vi.Viewport, outputAspect);
        }

        /// <summary>Read-only evaluation of the link state.</summary>
        public static SyncState Evaluate(RhinoDoc doc, CameraRecord r, out string detail)
        {
            detail = null;
            if (!r.IsLinked) return SyncState.NotLinked;

            bool nameOnly;
            int idx = FindLinked(doc, r, out nameOnly);
            if (idx < 0)
            {
                detail = "Named View \"" + r.LinkedViewName + "\" no longer exists. Use Create, Relink or Detach.";
                return SyncState.NamedViewMissing;
            }
            ViewInfo info = doc.NamedViews[idx];
            if (nameOnly)
            {
                detail = "A Named View called \"" + info.Name + "\" exists, but it is not the one this camera was linked to (it was deleted and re-created, or replaced). Relink, Push or Pull to confirm.";
                return SyncState.LinkUnresolved;
            }
            if (!info.Viewport.IsPerspectiveProjection)
            {
                detail = "Named View \"" + info.Name + "\" is a parallel projection and cannot be compared with a physical camera.";
                return SyncState.LinkUnresolved;
            }

            FramePose viewNow = ViewportService.PoseFromViewportInfo(info.Viewport, r.OutputAspect);
            FramePose camNow = CameraSolver.Solve(r).ToPose();
            if (!r.SyncedViewPose.IsValid || !r.SyncedCameraPose.IsValid)
            {
                detail = "The link to \"" + info.Name + "\" has never been synchronised. Push or Pull to establish it.";
                return SyncState.LinkUnresolved;
            }

            // The Named View is compared by its full frustum, so changing the camera's output aspect is never
            // mistaken for an edit of the Named View.
            double tol = ViewportService.PoseTolerance(doc);
            bool viewChanged = !FramePose.Approximately(ViewportService.RawPose(info.Viewport), r.SyncedViewPose, tol);
            bool camChanged = !FramePose.Approximately(camNow, r.SyncedCameraPose, tol);
            string renamed = info.Name != r.LinkedViewName ? " (renamed in Rhino to \"" + info.Name + "\")" : "";

            if (viewChanged && camChanged)
            {
                detail = "Both the camera and the Named View" + renamed + " changed since the last sync. Choose Push (camera wins) or Pull (Named View wins).";
                return SyncState.NamedViewChangedExternally;
            }
            if (viewChanged)
            {
                detail = "The Named View" + renamed + " was edited outside PhysCam. Pull to adopt it or Push to overwrite it.";
                return SyncState.NamedViewChangedExternally;
            }
            if (camChanged)
            {
                detail = "The camera changed since the last sync. Push to update the Named View" + renamed + ".";
                return SyncState.CameraChanged;
            }
            detail = renamed.Length > 0 ? "In sync" + renamed + "." : null;
            return SyncState.InSync;
        }

        /// <summary>Adopts a rename done in Rhino's Named Views panel. Only touches PhysCam's own record.</summary>
        public static bool AdoptRename(RhinoDoc doc, CameraRecord r)
        {
            bool nameOnly;
            int idx = FindLinked(doc, r, out nameOnly);
            if (idx < 0 || nameOnly) return false;
            string name = doc.NamedViews[idx].Name;
            if (name == r.LinkedViewName) return false;
            r.LinkedViewName = name;
            return true;
        }

        static void Snapshot(RhinoDoc doc, CameraRecord r, int index)
        {
            ViewInfo info = doc.NamedViews[index];
            r.LinkedViewName = info.Name;
            r.LinkedViewId = info.NamedViewId;
            r.SyncedViewPose = ViewportService.RawPose(info.Viewport);
            r.SyncedCameraPose = CameraSolver.Solve(r).ToPose();
        }

        /// <summary>Another camera of the store (not <paramref name="r"/>; <paramref name="r"/> may be null) linked to the Named View with this id, or null.</summary>
        public static CameraRecord OtherCameraLinkedTo(CameraStore store, CameraRecord r, Guid namedViewId)
        {
            if (namedViewId == Guid.Empty) return null;
            foreach (CameraRecord c in store.Cameras)
                if (c.LinkedViewId == namedViewId && (r == null || (!ReferenceEquals(c, r) && c.Id != r.Id))) return c;
            return null;
        }

        static int IndexOfId(RhinoDoc doc, Guid id)
        {
            if (id == Guid.Empty) return -1;
            for (int i = 0; i < doc.NamedViews.Count; i++)
                if (doc.NamedViews[i].NamedViewId == id) return i;
            return -1;
        }

        /// <summary>
        /// Checks, without writing, that saving <paramref name="r"/> as Named View <paramref name="name"/> cannot replace a
        /// Named View that belongs to something else: (a) the name resolves to a different Named View than the one the
        /// camera is linked to (several Named Views share the name), or (b) the Named View is linked to another camera.
        /// </summary>
        public static bool CanWriteNamedView(CameraStore store, CameraRecord r, string name, out string message)
        {
            message = null;
            RhinoDoc doc = store.Document;
            if (doc == null) { message = "The document is closed."; return false; }
            int index = doc.NamedViews.FindByName(name);
            if (index < 0) return true;   // a new Named View will be created
            Guid targetId = doc.NamedViews[index].NamedViewId;
            if (r.LinkedViewId != Guid.Empty && targetId != r.LinkedViewId && IndexOfId(doc, r.LinkedViewId) >= 0)
            {
                message = "Several Named Views are called \"" + name + "\" and Rhino would overwrite one that is not linked to \""
                    + r.Name + "\". Rename the duplicate Named View in Rhino first. Nothing was written.";
                return false;
            }
            CameraRecord other = OtherCameraLinkedTo(store, r, targetId);
            if (other != null)
            {
                message = "Named View \"" + name + "\" is also linked to camera \"" + other.Name
                    + "\". Detach one of the cameras first. Nothing was written.";
                return false;
            }
            return true;
        }

        /// <summary>
        /// Writes the camera projection into a Named View called <paramref name="name"/> (created when missing,
        /// replaced when present). The caller is responsible for having confirmed any overwrite. Refuses (without
        /// writing) when <see cref="CanWriteNamedView"/> fails.
        /// </summary>
        public static bool WriteNamedView(CameraStore store, CameraRecord r, string name, out string message)
        {
            if (!CanWriteNamedView(store, r, name, out message)) return false;
            RhinoDoc doc = store.Document;
            RhinoView view = doc.Views.ActiveView;
            if (view == null) { message = "No active view."; return false; }

            SolvedCamera s = CameraSolver.Solve(r);
            FramePose want = s.ToPose();
            // Rhino's NamedViewTable.Add(ViewInfo) ignores edits made to the ViewInfo's projection (verified in
            // Rhino 8.37: it stores the source viewport instead), so the dependable route is to let Rhino save a
            // viewport: put the camera projection on the active viewport for a moment, save, and put the view back.
            // Saving over an existing name replaces that Named View in place and keeps its id.
            RhinoViewport vp = view.ActiveViewport;
            Size size = vp.Size;
            if (size.Width <= 0 || size.Height <= 0) { message = "The active viewport has no size."; return false; }
            ViewportInfo fitted = ViewportService.BuildViewportInfo(r, s, (double)size.Width / size.Height, size);

            int index;
            var saved = new ViewportInfo(vp);   // (RhinoViewport.PopViewProjection does not restore reliably; verified)
            ViewportService.Suspend(true);
            try
            {
                vp.SetViewProjection(fitted, true);
                doc.NamedViews.Add(name, vp.Id);
            }
            finally
            {
                vp.SetViewProjection(saved, true);
                ViewportService.Suspend(false);
            }
            index = doc.NamedViews.FindByName(name);
            if (index < 0) { message = "Rhino refused to create the Named View."; return false; }
            if (!FramePose.Approximately(ViewportService.PoseFromViewportInfo(doc.NamedViews[index].Viewport, r.OutputAspect), want, ViewportService.PoseTolerance(doc)))
                message = "Rhino stored the Named View with a slightly different framing than the camera.";

            Snapshot(doc, r, index);
            doc.Modified = true;
            return true;
        }

        /// <summary>Creates a new linked Named View with a unique name derived from the camera name.</summary>
        public static bool CreateLinked(CameraStore store, CameraRecord r, out string message)
        {
            RhinoDoc doc = store.Document;
            string name = r.Name;
            for (int i = 2; doc.NamedViews.FindByName(name) >= 0; i++) name = r.Name + " " + i.ToString("00");
            return WriteNamedView(store, r, name, out message);
        }

        /// <summary>
        /// Push PhysCam -> Named View. Fails (without writing) when there is no resolvable target or when the target
        /// name is ambiguous / linked to another camera (see <see cref="CanWriteNamedView"/>).
        /// </summary>
        public static bool Push(CameraStore store, CameraRecord r, out string message)
        {
            RhinoDoc doc = store.Document;
            bool nameOnly;
            int idx = FindLinked(doc, r, out nameOnly);
            if (idx < 0) { message = "The linked Named View is missing. Use Create Named View or Relink."; return false; }
            return WriteNamedView(store, r, doc.NamedViews[idx].Name, out message);
        }

        /// <summary>Pull Named View -> PhysCam. The Named View is not modified.</summary>
        public static bool Pull(CameraStore store, CameraRecord r, out string message)
        {
            message = null;
            RhinoDoc doc = store.Document;
            bool nameOnly;
            int idx = FindLinked(doc, r, out nameOnly);
            if (idx < 0) { message = "The linked Named View is missing."; return false; }
            ViewInfo info = doc.NamedViews[idx];
            ViewportInfo vi = info.Viewport;
            if (!vi.IsPerspectiveProjection) { message = "\"" + info.Name + "\" is a parallel projection; PhysCam cameras are perspective cameras."; return false; }
            FramePose pose = ViewportService.PoseFromViewportInfo(vi, r.OutputAspect);
            if (!pose.IsValid) { message = "Could not read the Named View projection."; return false; }

            double dist = r.TargetDistance;
            if (vi.TargetPoint.IsValid)
            {
                double d = (vi.TargetPoint - vi.CameraLocation) * pose.Direction;
                if (d > 1e-6) dist = d;
            }
            bool hadAuto = r.AutoVertical;
            CameraSolver.ApplyPose(r, pose, dist);
            if (hadAuto && !r.AutoVertical)
                message = "Auto-vertical was switched off because the Named View is not a level (two-point) view.";
            Snapshot(doc, r, idx);
            return true;
        }

        /// <summary>
        /// Links to an existing Named View without changing either side. State becomes "Link unresolved" until Push or
        /// Pull, unless both already match. Refuses when another camera is already linked to that Named View.
        /// </summary>
        public static bool Relink(CameraStore store, CameraRecord r, string viewName, out string message)
        {
            message = null;
            RhinoDoc doc = store.Document;
            int idx = doc.NamedViews.FindByName(viewName);
            if (idx < 0) { message = "Named View \"" + viewName + "\" not found."; return false; }
            ViewInfo info = doc.NamedViews[idx];
            CameraRecord other = OtherCameraLinkedTo(store, r, info.NamedViewId);
            if (other != null)
            {
                message = "Named View \"" + info.Name + "\" is already linked to camera \"" + other.Name + "\". Detach it there first.";
                return false;
            }
            r.LinkedViewName = info.Name;
            r.LinkedViewId = info.NamedViewId;
            FramePose viewNow = ViewportService.PoseFromViewportInfo(info.Viewport, r.OutputAspect);
            FramePose camNow = CameraSolver.Solve(r).ToPose();
            if (FramePose.Approximately(viewNow, camNow, ViewportService.PoseTolerance(doc)))
            {
                r.SyncedViewPose = ViewportService.RawPose(info.Viewport);
                r.SyncedCameraPose = camNow;
            }
            else
            {
                r.SyncedViewPose = default(FramePose);
                r.SyncedCameraPose = default(FramePose);
            }
            return true;
        }

        public static void Detach(CameraRecord r)
        {
            r.LinkedViewName = null;
            r.LinkedViewId = Guid.Empty;
            r.SyncedCameraPose = default(FramePose);
            r.SyncedViewPose = default(FramePose);
        }

        /// <summary>
        /// Creates a new camera record from a Named View and links it (already in sync). The record is not yet added to
        /// the store. Refuses when another camera is already linked to that Named View.
        /// </summary>
        public static CameraRecord Import(CameraStore store, string viewName, out string message)
        {
            message = null;
            RhinoDoc doc = store.Document;
            int idx = doc.NamedViews.FindByName(viewName);
            if (idx < 0) { message = "Named View \"" + viewName + "\" not found."; return null; }
            ViewInfo info = doc.NamedViews[idx];
            if (!info.Viewport.IsPerspectiveProjection)
            {
                message = "\"" + viewName + "\" is a parallel projection; only perspective Named Views can be imported.";
                return null;
            }
            CameraRecord other = OtherCameraLinkedTo(store, null, info.NamedViewId);
            if (other != null)
            {
                message = "Named View \"" + info.Name + "\" is already linked to camera \"" + other.Name + "\". Nothing was imported.";
                return null;
            }
            var r = new CameraRecord { Name = store.UniqueName(info.Name) };
            CameraController.ApplyDocumentOutput(doc, r);
            r.LinkedViewName = info.Name;
            r.LinkedViewId = info.NamedViewId;
            string m;
            if (!Pull(store, r, out m)) { message = m; return null; }
            return r;
        }
    }
}
