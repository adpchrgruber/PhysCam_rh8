using System;
using System.Collections.Generic;
using System.Linq;
using PhysCam.Data;
using PhysCam.Model;
using PhysCam.Views;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;

namespace PhysCam.Display
{
    /// <summary>
    /// Makes manual near / far clipping real. Rhino re-fits a viewport's own frustum near / far to the scene on every
    /// redraw, so the values PhysCam puts into the projection never clip anything. Instead, every camera with manual
    /// clipping that is being looked through gets two Rhino clipping-plane objects (near and far) on the "PhysCam"
    /// layer, enabled only for the viewports that look through that camera.
    ///
    /// Verified on Rhino 8 (Mac): clipping-plane objects clip both the viewport and Rhino Render (Cycles), the plane
    /// itself is never rendered, and they keep clipping while hidden or while their layer is off or locked. The planes
    /// are therefore hidden objects, which keeps them out of every view. Cycles ignores a clipping plane's "depth"
    /// (slab) setting, which is why near and far are two separate planes.
    ///
    /// The planes are derived state: they exist only while a viewport looks through a manual-clip camera, and
    /// <see cref="Sync"/> rebuilds them from the records and the current camera views whenever something may have
    /// changed (record commit, look-through change, undo / redo, import, open, a user showing or deleting them).
    /// Stale planes (from a saved file, an import, Undo...) are deleted.
    /// </summary>
    internal static class ClipPlaneManager
    {
        public const string RoleNear = "clip-near";
        public const string RoleFar = "clip-far";

        static readonly HashSet<uint> _dirtyDocs = new HashSet<uint>();
        /// <summary>Documents just opened: removing planes saved in the file must not make the document "modified".</summary>
        static readonly HashSet<uint> _justOpened = new HashSet<uint>();
        static bool _attached;
        static int _busy;

        public static void Attach()
        {
            if (_attached) return;
            _attached = true;
            RhinoDoc.ModifyObjectAttributes += OnModifyAttributes;
            RhinoDoc.EndOpenDocument += OnEndOpenDocument;
            RhinoDoc.CloseDocument += (s, e) => { _dirtyDocs.Remove(e.DocumentSerialNumber); _justOpened.Remove(e.DocumentSerialNumber); };
        }

        public static bool IsClipRole(string role)
        {
            return role == RoleNear || role == RoleFar;
        }

        public static bool IsClipObject(RhinoObject obj)
        {
            return obj != null && obj.Attributes != null && IsClipRole(obj.Attributes.GetUserString(HelperManager.KeyRole));
        }

        public static void MarkDirty(uint docSerial) { _dirtyDocs.Add(docSerial); }

        public static void MarkDirty(RhinoDoc doc)
        {
            if (doc != null) _dirtyDocs.Add(doc.RuntimeSerialNumber);
        }

        /// <summary>Called by <see cref="HelperManager"/> for add / delete / undelete / replace events of clip objects.</summary>
        public static void NotifyObjectEvent(RhinoDoc doc)
        {
            if (_busy == 0) MarkDirty(doc);
        }

        static void OnModifyAttributes(object sender, RhinoModifyObjectAttributesEventArgs e)
        {
            // e.g. the Show command made a clip plane visible, or it was moved to another layer.
            if (_busy == 0 && IsClipObject(e.RhinoObject)) MarkDirty(e.Document);
        }

        static void OnEndOpenDocument(object sender, DocumentOpenEventArgs e)
        {
            if (e.Document == null) return;
            if (!e.Merge && !e.Reference) _justOpened.Add(e.Document.RuntimeSerialNumber);
            MarkDirty(e.Document);
        }

        /// <summary>
        /// Called on idle. Brings the clip planes of dirty documents in line. Does nothing while a command runs, so
        /// nothing here ends up inside that command's undo record.
        /// </summary>
        public static void ProcessDirty()
        {
            if (_dirtyDocs.Count == 0 || _busy > 0) return;
            if (Rhino.Commands.Command.InCommand()) return;
            uint[] serials = _dirtyDocs.ToArray();
            _dirtyDocs.Clear();
            foreach (uint serial in serials)
            {
                RhinoDoc doc = RhinoDoc.FromRuntimeSerialNumber(serial);
                CameraStore store = doc == null ? null : PhysCamPlugin.Instance.TryGetStore(doc);
                if (doc == null) continue;
                bool opened = _justOpened.Remove(serial);
                bool wasModified = doc.Modified;
                bool changed = Sync(doc, store);
                if (changed) doc.Views.Redraw();
                if (opened && !wasModified) doc.Modified = false;
            }
        }

        /// <summary>
        /// Creates, updates or deletes the clip-plane objects of <paramref name="doc"/> so they match the records and
        /// the viewports currently looking through a camera. Idempotent; returns true when the document changed.
        /// </summary>
        public static bool Sync(RhinoDoc doc, CameraStore store)
        {
            if (doc == null) return false;
            _dirtyDocs.Remove(doc.RuntimeSerialNumber);

            // Wanted: camera -> viewports looking through it, for cameras with manual clipping.
            var wanted = new Dictionary<Guid, List<Guid>>();
            if (store != null)
            {
                foreach (CameraRecord r in store.Cameras)
                {
                    if (r.AutoClip) continue;
                    List<Guid> vps = ViewportService.ViewportsThrough(r.Id, doc.RuntimeSerialNumber)
                        .Where(id => doc.Views.Any(v => v.ActiveViewport.Id == id)).ToList();
                    if (vps.Count > 0) wanted[r.Id] = vps;
                }
            }

            // Existing clip objects of this model (never of a reference model), hidden and locked ones included.
            var settings = new ObjectEnumeratorSettings
            {
                ObjectTypeFilter = ObjectType.ClipPlane,
                NormalObjects = true, LockedObjects = true, HiddenObjects = true,
                DeletedObjects = false, ReferenceObjects = false, IncludeLights = false, IncludeGrips = false,
            };
            var existing = new Dictionary<string, ClippingPlaneObject>();
            var surplus = new List<RhinoObject>();
            foreach (RhinoObject obj in doc.Objects.GetObjectList(settings))
            {
                if (obj.IsReference || !IsClipObject(obj)) continue;
                var cp = obj as ClippingPlaneObject;
                Guid id;
                string key = HelperManager.TryGetCameraId(obj, out id) ? id.ToString() + "|" + obj.Attributes.GetUserString(HelperManager.KeyRole) : null;
                if (cp == null || key == null || !wanted.ContainsKey(id) || existing.ContainsKey(key)) surplus.Add(obj);
                else existing[key] = cp;
            }

            bool changed = false;
            _busy++;
            HelperManager.Suppress(true);
            try
            {
                foreach (RhinoObject obj in surplus)
                    changed |= doc.Objects.Delete(obj, true, true);

                if (wanted.Count == 0) return changed;
                int layer = HelperManager.EnsureLayer(doc);
                foreach (KeyValuePair<Guid, List<Guid>> kv in wanted)
                {
                    CameraRecord r = store.Find(kv.Key);
                    SolvedCamera s = CameraSolver.Solve(r);
                    Plane nearPlane, farPlane;
                    s.ClipPlanes(r.NearClip, r.FarClip, out nearPlane, out farPlane);
                    double tol = Math.Max(doc.ModelAbsoluteTolerance * 1e-3, 1e-9 * Math.Max(1.0, r.FarClip));
                    changed |= Ensure(doc, r, s, RoleNear, nearPlane, r.NearClip, kv.Value, layer, existing, tol);
                    changed |= Ensure(doc, r, s, RoleFar, farPlane, r.FarClip, kv.Value, layer, existing, tol);
                }
            }
            finally
            {
                HelperManager.Suppress(false);
                _busy--;
            }
            return changed;
        }

        static bool Ensure(RhinoDoc doc, CameraRecord r, SolvedCamera s, string role, Plane plane, double distance,
            List<Guid> viewports, int layer, Dictionary<string, ClippingPlaneObject> existing, double tol)
        {
            // The rectangle only matters if someone shows the hidden plane: the frame at that distance, limited so a
            // huge far distance does not produce an absurd object.
            double d = Math.Min(distance, Math.Max(s.TargetDistance * PhysCamConduit.MaxDisplayedFarFactor, r.NearClip));
            double half = d * Math.Max(Math.Max(Math.Abs(s.TanLeft), Math.Abs(s.TanRight)), Math.Max(Math.Abs(s.TanBottom), Math.Abs(s.TanTop)));
            half = Math.Max(half * 1.05, 1e-3);
            string name = r.Name + (role == RoleNear ? ".NearClip" : ".FarClip");

            ClippingPlaneObject obj;
            existing.TryGetValue(r.Id.ToString() + "|" + role, out obj);
            if (obj == null)
            {
                var a = new ObjectAttributes { LayerIndex = layer, Name = name, Visible = false };
                a.SetUserString(HelperManager.KeyId, r.Id.ToString());
                a.SetUserString(HelperManager.KeyRole, role);
                Guid id = doc.Objects.AddClippingPlane(plane, half, half, viewports, a);
                if (id == Guid.Empty) return false;
                RhinoObject added = doc.Objects.FindId(id);
                if (added != null && added.Visible) doc.Objects.Hide(added, true);
                return true;
            }

            bool changed = false;
            ClippingPlaneSurface cps = obj.ClippingPlaneGeometry;
            Plane cur = cps.Plane;
            var curIds = new HashSet<Guid>(cps.ViewportIds());
            bool samePlane = cur.Origin.DistanceTo(plane.Origin) <= tol && cur.ZAxis * plane.ZAxis > 1.0 - 1e-12;
            if (!samePlane || !curIds.SetEquals(viewports) || cps.PlaneDepthEnabled)
            {
                var geometry = (ClippingPlaneSurface)cps.Duplicate();
                if (!samePlane) geometry.Transform(Transform.PlaneToPlane(cur, plane));
                foreach (Guid vp in curIds) if (!viewports.Contains(vp)) geometry.RemoveClipViewportId(vp);
                foreach (Guid vp in viewports) if (!curIds.Contains(vp)) geometry.AddClipViewportId(vp);
                geometry.PlaneDepthEnabled = false;
                changed |= doc.Objects.Replace(new ObjRef(doc, obj.Id), geometry, true);
            }

            RhinoObject live = doc.Objects.FindId(obj.Id);
            if (live != null && (live.Attributes.LayerIndex != layer || live.Attributes.Name != name))
            {
                ObjectAttributes a = live.Attributes.Duplicate();
                a.LayerIndex = layer;
                a.Name = name;
                changed |= doc.Objects.ModifyAttributes(live, a, true);
                live = doc.Objects.FindId(obj.Id);
            }
            if (live != null && live.Visible) changed |= doc.Objects.Hide(live, true);
            return changed;
        }
    }
}
