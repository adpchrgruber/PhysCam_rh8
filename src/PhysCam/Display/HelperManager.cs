using System;
using System.Collections.Generic;
using System.Drawing;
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
    /// Owns the selectable model-space helpers of each camera:
    ///   * camera glyph  - a block instance on the "PhysCam" layer whose transform is the camera frame
    ///   * target helper - a point object on the same layer
    /// Both are wireframe-only (curves / points) so they never show up in renders. The frustum and target line are
    /// drawn by <see cref="PhysCamConduit"/> and are not document objects.
    ///
    /// The camera record is the source of truth. When the user transforms a helper with normal Rhino tools
    /// (Move, Rotate, Gumball...), the change is detected on idle and written back into the record, after which the
    /// helpers are normalised again (e.g. the glyph re-aims at the target).
    ///
    /// A "user edit" is a difference between a helper object and the state PhysCam last wrote for it (not a
    /// difference from the record), so a helper that could not be updated never reverts its record. Reconciliation
    /// never runs while a Rhino command is running, so PhysCam's own bookkeeping (re-tagging copies...) stays out of
    /// the undo record of that command. Objects of worksession reference models are never touched.
    /// </summary>
    internal static class HelperManager
    {
        public const string LayerName = "PhysCam";
        public const string DefinitionName = "PhysCam.Glyph";
        public const string KeyId = "PhysCam.Id";
        public const string KeyRole = "PhysCam.Role";
        public const string RoleCamera = "camera";
        public const string RoleTarget = "target";

        const string DefinitionDescription = "PhysCam camera glyph (managed by the PhysCam plug-in)";

        /// <summary>
        /// A clipboard paste raises the same merge events as Import. Pasted helpers of a camera that already exists
        /// are treated as user copies (a new camera) when this is true, and as import duplicates (removed) when false.
        /// </summary>
        const bool PasteCreatesCopies = true;

        /// <summary>The helper state PhysCam last wrote (read back from the objects) for one camera.</summary>
        sealed class Written
        {
            public bool HasGlyph;
            public Transform Glyph;
            public bool HasTarget;
            public Point3d Target;
        }

        /// <summary>Runtime (not persisted) bookkeeping of one document.</summary>
        sealed class DocState
        {
            /// <summary>Camera id -> helper state PhysCam last wrote.</summary>
            public readonly Dictionary<Guid, Written> Written = new Dictionary<Guid, Written>();
            /// <summary>Glyph object id -> camera id it belonged to. Survives deletion so undo / redo can re-adopt.</summary>
            public readonly Dictionary<Guid, Guid> GlyphOwner = new Dictionary<Guid, Guid>();
            /// <summary>Cameras that were created from a copied glyph.</summary>
            public readonly HashSet<Guid> CopyBorn = new HashSet<Guid>();
            /// <summary>Copy-born cameras that were removed because their copy was undone; brought back on redo.</summary>
            public readonly Dictionary<Guid, CameraRecord> Stash = new Dictionary<Guid, CameraRecord>();
            /// <summary>Helper objects deleted / restored by Undo or Redo since the last reconcile.</summary>
            public readonly HashSet<Guid> UndoDeleted = new HashSet<Guid>();
            public readonly HashSet<Guid> UndoRestored = new HashSet<Guid>();
            /// <summary>Cameras whose record was restored by a custom undo event: helpers follow the record.</summary>
            public readonly HashSet<Guid> Restored = new HashSet<Guid>();
            /// <summary>Cameras removed by a custom undo event: left-over helpers are deleted.</summary>
            public readonly HashSet<Guid> Purge = new HashSet<Guid>();
            public bool ListChanged;

            public bool Importing;
            public bool ImportIsPaste;
            /// <summary>Camera ids present before the pending import (null = no import pending).</summary>
            public HashSet<Guid> PreImportIds;
            public readonly HashSet<Guid> ImportedObjects = new HashSet<Guid>();

            public bool DefinitionFailureLogged;
            public readonly HashSet<Guid> WriteFailureLogged = new HashSet<Guid>();
        }

        static int _suppress;
        static readonly HashSet<uint> _dirtyDocs = new HashSet<uint>();
        static readonly Dictionary<uint, DocState> _states = new Dictionary<uint, DocState>();
        static bool _attached;

        public static void Attach()
        {
            if (_attached) return;
            _attached = true;
            RhinoDoc.AddRhinoObject += OnAddObject;
            RhinoDoc.DeleteRhinoObject += OnDeleteObject;
            RhinoDoc.UndeleteRhinoObject += OnUndeleteObject;
            RhinoDoc.ReplaceRhinoObject += OnReplaceObject;
            RhinoDoc.SelectObjects += OnSelectObjects;
            RhinoDoc.BeginOpenDocument += OnBeginOpenDocument;
            RhinoDoc.EndOpenDocument += OnEndOpenDocument;
            RhinoDoc.CloseDocument += OnCloseDocument;
        }

        static DocState State(RhinoDoc doc)
        {
            DocState st;
            if (!_states.TryGetValue(doc.RuntimeSerialNumber, out st))
            {
                st = new DocState();
                _states[doc.RuntimeSerialNumber] = st;
            }
            return st;
        }

        public static void MarkDirty(RhinoDoc doc)
        {
            if (doc != null) _dirtyDocs.Add(doc.RuntimeSerialNumber);
        }

        /// <summary>
        /// Tells the helper manager that a record was restored (or re-created) by an undo / redo event. On the next
        /// idle the helpers are made to follow the record; their current state is not read back as a user edit.
        /// Safe to call from a custom undo handler: it does not modify the document.
        /// </summary>
        public static void NotifyRecordRestored(RhinoDoc doc, Guid cameraId)
        {
            if (doc == null) return;
            DocState st = State(doc);
            st.Restored.Add(cameraId);
            st.Purge.Remove(cameraId);
            st.Stash.Remove(cameraId);
            st.ListChanged = true;
            MarkDirty(doc);
        }

        /// <summary>
        /// Tells the helper manager that a record was removed by an undo / redo event. Helper objects that still
        /// carry its id are deleted on the next idle. Safe to call from a custom undo handler.
        /// </summary>
        public static void NotifyRecordRemoved(RhinoDoc doc, Guid cameraId)
        {
            if (doc == null) return;
            DocState st = State(doc);
            st.Purge.Add(cameraId);
            st.Restored.Remove(cameraId);
            st.ListChanged = true;
            MarkDirty(doc);
        }

        // ------------------------------------------------------------------ document events

        static bool IsTrackedHelper(RhinoObject obj)
        {
            if (obj == null || !IsHelper(obj) || obj.IsReference || obj.Document == null) return false;
            // Clipping planes are derived state owned by ClipPlaneManager, not camera helpers.
            if (ClipPlaneManager.IsClipObject(obj)) { ClipPlaneManager.NotifyObjectEvent(obj.Document); return false; }
            return true;
        }

        /// <summary>Lets other PhysCam code change helper-tagged objects without triggering reconciliation.</summary>
        public static void Suppress(bool on)
        {
            if (on) _suppress++;
            else _suppress--;
        }

        static bool InUndoRedo(RhinoDoc doc)
        {
            try { return doc.UndoActive || doc.RedoActive; }
            catch (Exception) { return false; }
        }

        static void OnAddObject(object sender, RhinoObjectEventArgs e)
        {
            if (_suppress > 0 || !IsTrackedHelper(e.TheObject)) return;
            RhinoDoc doc = e.TheObject.Document;
            DocState st = State(doc);
            if (st.Importing && !(st.ImportIsPaste && PasteCreatesCopies)) st.ImportedObjects.Add(e.TheObject.Id);
            if (InUndoRedo(doc)) st.UndoRestored.Add(e.TheObject.Id);
            MarkDirty(doc);
        }

        static void OnDeleteObject(object sender, RhinoObjectEventArgs e)
        {
            if (_suppress > 0 || !IsTrackedHelper(e.TheObject)) return;
            RhinoDoc doc = e.TheObject.Document;
            if (InUndoRedo(doc))
            {
                DocState st = State(doc);
                st.UndoDeleted.Add(e.TheObject.Id);
                st.UndoRestored.Remove(e.TheObject.Id);
            }
            MarkDirty(doc);
        }

        static void OnUndeleteObject(object sender, RhinoObjectEventArgs e)
        {
            if (_suppress > 0 || !IsTrackedHelper(e.TheObject)) return;
            RhinoDoc doc = e.TheObject.Document;
            if (InUndoRedo(doc))
            {
                DocState st = State(doc);
                st.UndoRestored.Add(e.TheObject.Id);
                st.UndoDeleted.Remove(e.TheObject.Id);
            }
            MarkDirty(doc);
        }

        static void OnReplaceObject(object sender, RhinoReplaceObjectEventArgs e)
        {
            if (_suppress > 0) return;
            if (ClipPlaneManager.IsClipObject(e.NewRhinoObject) || ClipPlaneManager.IsClipObject(e.OldRhinoObject))
            {
                ClipPlaneManager.NotifyObjectEvent(e.Document);
                return;
            }
            if (IsHelper(e.NewRhinoObject) || IsHelper(e.OldRhinoObject)) MarkDirty(e.Document);
        }

        static void OnBeginOpenDocument(object sender, DocumentOpenEventArgs e)
        {
            RhinoDoc doc = e.Document;
            if (doc == null) return;
            DocState st = State(doc);
            // Only a merge (Import, Paste, Insert of a file) can collide with cameras that already exist here.
            st.Importing = e.Merge && !e.Reference;
            if (!st.Importing) return;
            st.ImportIsPaste = IsPasteRunning();
            if (st.PreImportIds == null)
            {
                st.PreImportIds = new HashSet<Guid>();
                CameraStore store = PhysCamPlugin.Instance.TryGetStore(doc);
                if (store != null)
                    foreach (CameraRecord r in store.Cameras) st.PreImportIds.Add(r.Id);
            }
        }

        static void OnEndOpenDocument(object sender, DocumentOpenEventArgs e)
        {
            RhinoDoc doc = e.Document;
            if (doc == null) return;
            DocState st = State(doc);
            bool wasImporting = st.Importing;
            st.Importing = false;
            if (wasImporting) MarkDirty(doc);
        }

        static void OnCloseDocument(object sender, DocumentEventArgs e)
        {
            _states.Remove(e.DocumentSerialNumber);
            _dirtyDocs.Remove(e.DocumentSerialNumber);
        }

        static bool IsPasteRunning()
        {
            try
            {
                foreach (Guid id in Rhino.Commands.Command.GetCommandStack())
                {
                    string name = Rhino.Commands.Command.LookupCommandName(id, true);
                    if (string.Equals(name, "Paste", StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            catch (Exception) { }
            return false;
        }

        static void OnSelectObjects(object sender, RhinoObjectSelectionEventArgs e)
        {
            if (!e.Selected || e.Document == null) return;
            CameraStore store = PhysCamPlugin.Instance.TryGetStore(e.Document);
            if (store == null) return;
            foreach (RhinoObject obj in e.RhinoObjects)
            {
                Guid id;
                if (!TryGetCameraId(obj, out id) || store.Find(id) == null) continue;
                if (store.SelectedCameraId != id)
                {
                    store.SelectedCameraId = id;
                    store.RaiseChanged();
                    e.Document.Views.Redraw();
                }
                break;
            }
        }

        public static bool IsHelper(RhinoObject obj)
        {
            return obj != null && obj.Attributes != null && !string.IsNullOrEmpty(obj.Attributes.GetUserString(KeyId));
        }

        public static bool TryGetCameraId(RhinoObject obj, out Guid id)
        {
            id = Guid.Empty;
            if (obj == null || obj.Attributes == null) return false;
            string s = obj.Attributes.GetUserString(KeyId);
            return !string.IsNullOrEmpty(s) && Guid.TryParse(s, out id);
        }

        static string RoleOf(RhinoObject obj)
        {
            return obj.Attributes.GetUserString(KeyRole) ?? "";
        }

        // ------------------------------------------------------------------ layer / block definition

        public static int EnsureLayer(RhinoDoc doc)
        {
            Layer layer = doc.Layers.FindName(LayerName);
            if (layer != null && !layer.IsReference)
            {
                if (layer.IsDeleted) doc.Layers.Undelete(layer.Index);
                return layer.Index;
            }
            var l = new Layer { Name = LayerName, Color = Color.FromArgb(235, 120, 20) };
            return doc.Layers.Add(l);
        }

        public static int FindLayerIndex(RhinoDoc doc)
        {
            Layer layer = doc.Layers.FindName(LayerName);
            return layer == null || layer.IsDeleted ? -1 : layer.Index;
        }

        static bool IsGlyphDefinition(InstanceDefinition def)
        {
            if (def == null || def.IsReference) return false;
            string name = def.Name ?? "";
            if (string.Equals(name, DefinitionName, StringComparison.OrdinalIgnoreCase)) return true;
            // A definition PhysCam had to create under a unique name (see below).
            return name.StartsWith(DefinitionName, StringComparison.OrdinalIgnoreCase) && def.Description == DefinitionDescription;
        }

        /// <summary>
        /// Returns the index of the glyph block definition, creating it when needed. A deleted definition is
        /// undeleted; when that fails the definition is recreated (under a unique name if the name is still taken).
        /// Returns -1 when no definition could be made available.
        /// </summary>
        static int EnsureDefinition(RhinoDoc doc, int layerIndex)
        {
            InstanceDefinition[] all = doc.InstanceDefinitions.GetList(false) ?? new InstanceDefinition[0];
            foreach (InstanceDefinition d in all)
                if (IsGlyphDefinition(d) && !d.IsDeleted) return d.Index;

            foreach (InstanceDefinition d in all)
            {
                if (!IsGlyphDefinition(d) || !d.IsDeleted) continue;
                int index = d.Index;
                try
                {
                    if (doc.InstanceDefinitions.Undelete(index))
                    {
                        InstanceDefinition back = doc.InstanceDefinitions[index];
                        if (back != null && !back.IsDeleted) return index;
                    }
                }
                catch (Exception) { }
            }

            var geometry = new List<GeometryBase>();
            var attributes = new List<ObjectAttributes>();
            foreach (double[] p in GlyphData.Polylines)
            {
                var pts = new List<Point3d>();
                for (int i = 1; i + 2 < p.Length; i += 3) pts.Add(new Point3d(p[i], p[i + 1], p[i + 2]));
                if (p[0] > 0.5) pts.Add(pts[0]);
                geometry.Add(new PolylineCurve(pts));
            }
            foreach (double[] c in GlyphData.Circles)
            {
                var plane = new Plane(new Point3d(c[0], c[1], c[2]), new Vector3d(c[3], c[4], c[5]));
                geometry.Add(new ArcCurve(new Circle(plane, c[6])));
            }
            for (int i = 0; i < geometry.Count; i++)
                attributes.Add(new ObjectAttributes { LayerIndex = layerIndex, ColorSource = ObjectColorSource.ColorFromParent });

            int def = doc.InstanceDefinitions.Add(DefinitionName, DefinitionDescription, Point3d.Origin, geometry, attributes);
            if (def >= 0) return def;

            // The name is still occupied (e.g. by a deleted definition that cannot be undeleted, or a reference block).
            string unique = null;
            try { unique = doc.InstanceDefinitions.GetUnusedInstanceDefinitionName(DefinitionName); }
            catch (Exception) { }
            if (string.IsNullOrEmpty(unique) || string.Equals(unique, DefinitionName, StringComparison.OrdinalIgnoreCase))
                unique = DefinitionName + " " + Guid.NewGuid().ToString("N").Substring(0, 8);
            return doc.InstanceDefinitions.Add(unique, DefinitionDescription, Point3d.Origin, geometry, attributes);
        }

        // ------------------------------------------------------------------ transforms

        /// <summary>Glyph block space (lens +X, up +Z) to world, scaled to <paramref name="size"/> model units.</summary>
        public static Transform GlyphXform(SolvedCamera s, double size)
        {
            double k = size / GlyphData.IconLength;
            Vector3d x = s.Forward * k, y = -s.Right * k, z = s.Up * k;
            Transform t = Transform.Identity;
            t.M00 = x.X; t.M10 = x.Y; t.M20 = x.Z;
            t.M01 = y.X; t.M11 = y.Y; t.M21 = y.Z;
            t.M02 = z.X; t.M12 = z.Y; t.M22 = z.Z;
            t.M03 = s.Location.X; t.M13 = s.Location.Y; t.M23 = s.Location.Z;
            return t;
        }

        static bool DecodeGlyph(Transform g, out Point3d location, out Vector3d forward, out Vector3d up)
        {
            location = new Point3d(g.M03, g.M13, g.M23);
            forward = new Vector3d(g.M00, g.M10, g.M20);
            up = new Vector3d(g.M02, g.M12, g.M22);
            if (!forward.Unitize()) return false;
            up -= forward * (up * forward);
            return up.Unitize();
        }

        static bool SameXform(Transform a, Transform b, double tol)
        {
            for (int i = 0; i < 3; i++)
                for (int j = 0; j < 4; j++)
                    if (Math.Abs(a[i, j] - b[i, j]) > tol) return false;
            return true;
        }

        // ------------------------------------------------------------------ record -> helpers

        public static void SyncAll(CameraStore store)
        {
            foreach (CameraRecord r in store.Cameras) SyncHelpers(store, r);
        }

        /// <summary>
        /// Creates, updates or removes the helper objects so they match the record, and remembers the state that
        /// was written. When the glyph definition cannot be made available the helpers are switched off
        /// (<see cref="CameraRecord.HelpersVisible"/> = false) and the reason is logged.
        /// </summary>
        public static void SyncHelpers(CameraStore store, CameraRecord r)
        {
            RhinoDoc doc = store.Document;
            if (doc == null) return;
            DocState st = State(doc);
            _suppress++;
            try
            {
                if (!r.HelpersVisible)
                {
                    // The last-written state is kept: it is the baseline if Undo brings the glyph back.
                    DeleteHelperObjects(doc, r);
                    return;
                }

                int layer = EnsureLayer(doc);
                int def = layer < 0 ? -1 : EnsureDefinition(doc, layer);
                if (def < 0)
                {
                    r.HelpersVisible = false;
                    DeleteHelperObjects(doc, r);
                    if (!st.DefinitionFailureLogged)
                    {
                        st.DefinitionFailureLogged = true;
                        RhinoApp.WriteLine(layer < 0
                            ? "PhysCam: could not create the \"" + LayerName + "\" layer; camera helpers were switched off."
                            : "PhysCam: could not create the block definition \"" + DefinitionName + "\" (is a block of that name locked or part of a reference model?). Camera helpers were switched off; re-enable \"Show helpers\" in the PhysCam panel to try again.");
                    }
                    return;
                }
                st.DefinitionFailureLogged = false;

                SolvedCamera s = CameraSolver.Solve(r);
                Transform want = GlyphXform(s, store.EffectiveGlyphSize);
                double tol = Math.Max(doc.ModelAbsoluteTolerance * 1e-3, 1e-9);

                var glyph = FindLive(doc, r.GlyphObjectId) as InstanceObject;
                if (glyph != null && glyph.IsReference) glyph = null;
                if (glyph == null)
                {
                    r.GlyphObjectId = doc.Objects.AddInstanceObject(def, want, MakeAttributes(r, RoleCamera, layer));
                }
                else
                {
                    bool sameDefinition = glyph.InstanceDefinition != null && glyph.InstanceDefinition.Index == def;
                    if (!sameDefinition || !SameXform(glyph.InstanceXform, want, tol))
                        r.GlyphObjectId = WriteGlyph(doc, glyph, want, def, sameDefinition);
                    RenameIfNeeded(doc, r.GlyphObjectId, r.Name);
                }

                RhinoObject target = FindLive(doc, r.TargetObjectId);
                if (target != null && target.IsReference) target = null;
                var targetPoint = target == null ? null : target.Geometry as Rhino.Geometry.Point;
                if (targetPoint == null)
                {
                    if (target != null) doc.Objects.Delete(target, true, true);
                    r.TargetObjectId = doc.Objects.AddPoint(r.Target, MakeAttributes(r, RoleTarget, layer));
                }
                else
                {
                    if (targetPoint.Location.DistanceTo(r.Target) > tol)
                        r.TargetObjectId = WriteTarget(doc, target, r.Target);
                    RenameIfNeeded(doc, r.TargetObjectId, r.Name + ".Target");
                }

                Remember(doc, st, r);

                // Report (once) when the helpers could not be brought in line with the record.
                Written w;
                st.Written.TryGetValue(r.Id, out w);
                bool ok = w != null && w.HasGlyph && SameXform(w.Glyph, want, Math.Max(tol * 10.0, 1e-8))
                    && w.HasTarget && w.Target.DistanceTo(r.Target) <= Math.Max(tol * 10.0, 1e-8);
                if (ok) st.WriteFailureLogged.Remove(r.Id);
                else if (st.WriteFailureLogged.Add(r.Id))
                    RhinoApp.WriteLine("PhysCam: the helper objects of \"" + r.Name + "\" could not be updated (locked or protected?). The camera itself is unaffected.");
            }
            finally { _suppress--; }
        }

        /// <summary>Stores the current state of the camera's live helper objects as "what PhysCam wrote".</summary>
        static void Remember(RhinoDoc doc, DocState st, CameraRecord r)
        {
            var w = new Written();
            var glyph = FindLive(doc, r.GlyphObjectId) as InstanceObject;
            if (glyph != null)
            {
                w.HasGlyph = true;
                w.Glyph = glyph.InstanceXform;
                st.GlyphOwner[glyph.Id] = r.Id;
            }
            RhinoObject target = FindLive(doc, r.TargetObjectId);
            var tp = target == null ? null : target.Geometry as Rhino.Geometry.Point;
            if (tp != null)
            {
                w.HasTarget = true;
                w.Target = tp.Location;
            }
            st.Written[r.Id] = w;
        }

        /// <summary>
        /// Moves the glyph to <paramref name="want"/> by replacing its geometry in place (ignoring lock / hidden
        /// modes, so neither the object nor its layer is ever unlocked - touching the layer table makes the Layers
        /// panel refresh on every update). Falls back to delete + re-add. Returns the id of the live glyph
        /// afterwards (the unchanged glyph when every attempt failed).
        /// </summary>
        static Guid WriteGlyph(RhinoDoc doc, InstanceObject glyph, Transform want, int def, bool sameDefinition)
        {
            InstanceDefinition idef = def >= 0 && def < doc.InstanceDefinitions.Count ? doc.InstanceDefinitions[def] : null;
            if (idef != null && doc.Objects.Replace(glyph.Id, new InstanceReferenceGeometry(idef.Id, want), true))
                return glyph.Id;

            ObjectAttributes a = glyph.Attributes.Duplicate();
            a.ObjectId = Guid.Empty;
            if (doc.Objects.Delete(glyph, true, true))
            {
                Guid id = doc.Objects.AddInstanceObject(def, want, a);
                if (id != Guid.Empty) return id;
            }
            return glyph.Id;   // could not be changed at all; the caller reports it
        }

        /// <summary>Moves the target point, with the same approach as <see cref="WriteGlyph"/>.</summary>
        static Guid WriteTarget(RhinoDoc doc, RhinoObject target, Point3d location)
        {
            if (doc.Objects.Replace(target.Id, new Rhino.Geometry.Point(location), true)) return target.Id;

            ObjectAttributes a = target.Attributes.Duplicate();
            a.ObjectId = Guid.Empty;
            if (doc.Objects.Delete(target, true, true))
            {
                Guid id = doc.Objects.AddPoint(location, a);
                if (id != Guid.Empty) return id;
            }
            return target.Id;
        }

        static ObjectAttributes MakeAttributes(CameraRecord r, string role, int layer)
        {
            var a = new ObjectAttributes
            {
                LayerIndex = layer,
                Name = role == RoleTarget ? r.Name + ".Target" : r.Name,
            };
            a.SetUserString(KeyId, r.Id.ToString());
            a.SetUserString(KeyRole, role);
            return a;
        }

        static void RenameIfNeeded(RhinoDoc doc, Guid id, string name)
        {
            RhinoObject obj = FindLive(doc, id);
            if (obj == null || obj.Attributes.Name == name) return;
            ObjectAttributes a = obj.Attributes.Duplicate();
            a.Name = name;
            doc.Objects.ModifyAttributes(obj, a, true);
        }

        static RhinoObject FindLive(RhinoDoc doc, Guid id)
        {
            if (id == Guid.Empty) return null;
            RhinoObject obj = doc.Objects.FindId(id);
            return obj == null || obj.IsDeleted ? null : obj;
        }

        /// <summary>Like <see cref="FindLive"/>, but never returns an object of a reference model.</summary>
        static RhinoObject FindOwnLive(RhinoDoc doc, Guid id)
        {
            RhinoObject obj = FindLive(doc, id);
            return obj == null || obj.IsReference ? null : obj;
        }

        public static void DeleteHelperObjects(RhinoDoc doc, CameraRecord r)
        {
            _suppress++;
            try
            {
                DeleteObject(doc, FindOwnLive(doc, r.GlyphObjectId));
                DeleteObject(doc, FindOwnLive(doc, r.TargetObjectId));
                r.GlyphObjectId = Guid.Empty;
                r.TargetObjectId = Guid.Empty;
            }
            finally { _suppress--; }
        }

        /// <summary>Deletes a helper object regardless of lock / hide state. Never deletes reference objects.</summary>
        static bool DeleteObject(RhinoDoc doc, RhinoObject obj)
        {
            if (obj == null || obj.IsReference) return false;
            _suppress++;
            try { return doc.Objects.Delete(obj, true, true); }
            finally { _suppress--; }
        }

        /// <summary>True when the camera's helpers are currently displayed (layer on, object not hidden).</summary>
        public static bool AreHelpersShown(RhinoDoc doc, CameraRecord r)
        {
            if (!r.HelpersVisible) return false;
            RhinoObject glyph = FindLive(doc, r.GlyphObjectId);
            return glyph != null && glyph.Visible;
        }

        // ------------------------------------------------------------------ helpers -> record

        /// <summary>
        /// Called on idle. Applies user edits of helper objects to the camera records. Does nothing while a Rhino
        /// command is running (the documents stay marked dirty and are processed once the command has ended), so
        /// nothing PhysCam changes here can end up inside that command's undo record.
        /// </summary>
        public static void ProcessDirty()
        {
            if (_dirtyDocs.Count == 0 || _suppress > 0) return;
            if (Rhino.Commands.Command.InCommand()) return;
            uint[] serials = _dirtyDocs.ToArray();
            _dirtyDocs.Clear();
            foreach (uint serial in serials)
            {
                RhinoDoc doc = RhinoDoc.FromRuntimeSerialNumber(serial);
                if (doc == null) continue;
                CameraStore store = PhysCamPlugin.Instance.TryGetStore(doc);
                if (store == null) continue;
                try { Reconcile(store, doc); }
                catch (Exception ex) { RhinoApp.WriteLine("PhysCam: helper update failed: " + ex.Message); }
            }
        }

        static void Reconcile(CameraStore store, RhinoDoc doc)
        {
            DocState st = State(doc);
            var changed = new List<CameraRecord>();
            bool listChanged = st.ListChanged;
            st.ListChanged = false;

            // Every live object of this model (never of a reference model) that carries a PhysCam tag.
            var tagged = new List<RhinoObject>();
            var settings = new ObjectEnumeratorSettings { NormalObjects = true, LockedObjects = true, HiddenObjects = true, DeletedObjects = false, IncludeLights = false, IncludeGrips = false };
            foreach (RhinoObject obj in doc.Objects.GetObjectList(settings))
                if (IsHelper(obj) && !obj.IsReference && !ClipPlaneManager.IsClipObject(obj)) tagged.Add(obj);

            // Helpers of cameras that an undo / redo event removed.
            if (st.Purge.Count > 0)
            {
                foreach (RhinoObject o in tagged.ToArray())
                {
                    Guid id;
                    if (!TryGetCameraId(o, out id) || !st.Purge.Contains(id) || store.Find(id) != null) continue;
                    DeleteObject(doc, o);
                    tagged.Remove(o);
                }
                foreach (Guid id in st.Purge) st.Written.Remove(id);
                st.Purge.Clear();
            }

            // Objects that a record still references by id are spoken for before any fallback matching.
            var owned = new HashSet<Guid>();
            foreach (CameraRecord r in store.Cameras)
            {
                RhinoObject g = FindOwnLive(doc, r.GlyphObjectId);
                if (g is InstanceObject) owned.Add(g.Id);
                RhinoObject t = FindOwnLive(doc, r.TargetObjectId);
                if (t != null) owned.Add(t.Id);
            }

            foreach (CameraRecord r in store.Cameras.ToArray())
            {
                bool restored = st.Restored.Contains(r.Id);
                Guid lastGlyphId = r.GlyphObjectId;
                var glyph = FindOwnLive(doc, r.GlyphObjectId) as InstanceObject;
                RhinoObject target = FindOwnLive(doc, r.TargetObjectId);

                // The stored id is gone: object ids change on import / paste, and Undo / Redo can bring back a
                // glyph that this camera owned earlier. Fall back to the ownership history, then to the tag.
                if (glyph == null)
                {
                    glyph = FindGlyphFor(st, store, tagged, r.Id, owned);
                    if (glyph != null)
                    {
                        r.GlyphObjectId = glyph.Id;
                        owned.Add(glyph.Id);
                        st.GlyphOwner[glyph.Id] = r.Id;
                        Guid tagId;
                        if (!TryGetCameraId(glyph, out tagId) || tagId != r.Id) Retag(doc, glyph, r, RoleCamera);
                    }
                }
                if (target == null && glyph != null)
                {
                    target = FindTagged(tagged, r.Id, RoleTarget, owned);
                    if (target != null)
                    {
                        r.TargetObjectId = target.Id;
                        owned.Add(target.Id);
                    }
                }

                if (restored)
                {
                    // The record was just restored by Undo / Redo: the helpers follow the record.
                    changed.Add(r);
                    continue;
                }

                bool readopted = false;
                if (!r.HelpersVisible)
                {
                    if (glyph == null) continue;
                    // A glyph of a camera with hidden helpers is back (Undo of its deletion): adopt it again.
                    r.HelpersVisible = true;
                    readopted = true;
                    RhinoApp.WriteLine("PhysCam: helpers of \"" + r.Name + "\" were restored.");
                }

                if (glyph == null)
                {
                    if (st.CopyBorn.Contains(r.Id) && lastGlyphId != Guid.Empty && st.UndoDeleted.Contains(lastGlyphId))
                    {
                        // The copy that created this camera was undone: the camera goes with it (Redo brings it back).
                        ViewportService.ReleaseCamera(r.Id);
                        DeleteHelperObjects(doc, r);
                        store.Cameras.Remove(r);
                        if (store.SelectedCameraId == r.Id) store.SelectedCameraId = Guid.Empty;
                        st.Stash[r.Id] = r;
                        listChanged = true;
                        RhinoApp.WriteLine("PhysCam: removed camera \"" + r.Name + "\" (the copy that created it was undone).");
                        continue;
                    }
                    // The user deleted the camera glyph: hide the helpers, keep the camera record.
                    r.HelpersVisible = false;
                    DeleteHelperObjects(doc, r);
                    RhinoApp.WriteLine("PhysCam: helpers of \"" + r.Name + "\" were deleted. The camera is kept; re-enable \"Show helpers\" in the PhysCam panel to bring them back.");
                    changed.Add(r);
                    continue;
                }
                if (ApplyHelperEdit(store, doc, st, r, glyph, target)) changed.Add(r);
                else if (target == null || readopted) changed.Add(r);   // target helper needs to be recreated
            }

            // Tagged objects that no record owns.
            var orphans = tagged.Where(o => !owned.Contains(o.Id)).ToList();
            var orphanTargets = orphans.Where(o => RoleOf(o) == RoleTarget).ToList();
            int importDuplicates = 0;
            foreach (RhinoObject o in orphans.Where(o => RoleOf(o) == RoleCamera))
            {
                var inst = o as InstanceObject;
                Point3d loc; Vector3d fwd, up;
                if (inst == null || !DecodeGlyph(inst.InstanceXform, out loc, out fwd, out up)) { Untag(doc, o); continue; }

                Guid sourceId;
                TryGetCameraId(o, out sourceId);
                CameraRecord source = store.Find(sourceId);
                Guid ownerId;
                bool hasOwner = st.GlyphOwner.TryGetValue(o.Id, out ownerId);

                // Redo of an undone copy: bring the removed camera back instead of creating another one.
                CameraRecord back = null;
                if (hasOwner) st.Stash.TryGetValue(ownerId, out back);
                if (back == null && source == null) st.Stash.TryGetValue(sourceId, out back);
                if (back != null)
                {
                    st.Stash.Remove(back.Id);
                    if (store.FindByName(back.Name) != null) back.Name = store.UniqueName(back.Name);
                    back.HelpersVisible = true;
                    back.GlyphObjectId = o.Id;
                    back.TargetObjectId = Guid.Empty;
                    store.Cameras.Add(back);
                    st.GlyphOwner[o.Id] = back.Id;
                    Retag(doc, o, back, RoleCamera);
                    ApplyHelperEdit(store, doc, st, back, inst, null);
                    changed.Add(back);
                    listChanged = true;
                    RhinoApp.WriteLine("PhysCam: restored camera \"" + back.Name + "\".");
                    continue;
                }

                // Imported helper of a camera that is already present in this document: a duplicate, not a copy.
                if (st.ImportedObjects.Contains(o.Id) && source != null)
                {
                    foreach (RhinoObject t in orphanTargets.Where(t => st.ImportedObjects.Contains(t.Id) && TagIs(t, sourceId)).ToArray())
                    {
                        orphanTargets.Remove(t);
                        DeleteObject(doc, t);
                    }
                    DeleteObject(doc, o);
                    importDuplicates++;
                    RhinoApp.WriteLine("PhysCam: skipped the imported helper of camera \"" + source.Name + "\" - this camera already exists in the document.");
                    continue;
                }

                // A stale helper that Undo / Redo brought back: its camera was deleted, or has another glyph by now.
                if (st.UndoRestored.Contains(o.Id) && (source == null || (hasOwner && ownerId == sourceId)))
                {
                    DeleteObject(doc, o);
                    continue;
                }

                // Everything else is a copy (Copy, Ctrl+drag, paste). A copied glyph becomes a new camera.
                CameraRecord copy = source != null ? source.CloneAsNew(store.UniqueName(source.Name + " copy")) : new CameraRecord { Name = store.UniqueName("PhysCam") };
                copy.HelpersVisible = true;
                copy.Position = loc;
                copy.Target = loc + fwd * (store.EffectiveGlyphSize * 10.0);
                if (source != null)
                {
                    // The copy frames what the source framed, moved rigidly with the glyph: express the source's
                    // station and target in the source glyph frame and rebuild them in the frame of the copy.
                    // (For an auto-vertical camera the glyph axis is the levelled axis, not the aim direction.)
                    SolvedCamera ss = CameraSolver.Solve(source);
                    Point3d baseLoc = ss.Location;
                    Vector3d baseFwd = ss.Forward, baseUp = ss.Up;
                    Written sw;
                    if (!changed.Contains(source) && st.Written.TryGetValue(source.Id, out sw) && sw.HasGlyph)
                    {
                        Point3d l; Vector3d f, u;
                        if (DecodeGlyph(sw.Glyph, out l, out f, out u)) { baseLoc = l; baseFwd = f; baseUp = u; }
                    }
                    Vector3d baseRight = Vector3d.CrossProduct(baseFwd, baseUp);
                    Vector3d right = Vector3d.CrossProduct(fwd, up);
                    Vector3d relP = source.Position - baseLoc, relT = source.Target - baseLoc;
                    copy.Position = loc + fwd * (relP * baseFwd) + right * (relP * baseRight) + up * (relP * baseUp);
                    copy.Target = loc + fwd * (relT * baseFwd) + right * (relT * baseRight) + up * (relT * baseUp);
                }

                // If the target helper was copied along with the glyph, use it.
                RhinoObject pairedTarget = orphanTargets.FirstOrDefault(t => TagIs(t, sourceId));
                if (pairedTarget != null && pairedTarget.Geometry is Rhino.Geometry.Point)
                {
                    copy.Target = ((Rhino.Geometry.Point)pairedTarget.Geometry).Location;
                    orphanTargets.Remove(pairedTarget);
                    Retag(doc, pairedTarget, copy, RoleTarget);
                    copy.TargetObjectId = pairedTarget.Id;
                }
                if (!copy.AutoVertical) copy.RollDegrees = CameraSolver.RollFromUp(copy.Target - copy.Position, copy.UpVector, up);
                copy.Sanitize();
                Retag(doc, o, copy, RoleCamera);
                copy.GlyphObjectId = o.Id;
                st.GlyphOwner[o.Id] = copy.Id;
                st.CopyBorn.Add(copy.Id);
                store.Cameras.Add(copy);
                changed.Add(copy);
                listChanged = true;
                RhinoApp.WriteLine("PhysCam: created camera \"" + copy.Name + "\" from a copied helper.");
            }

            // Left-over targets have no glyph to belong to.
            foreach (RhinoObject t in orphanTargets)
            {
                Guid tid;
                TryGetCameraId(t, out tid);
                CameraRecord owner = store.Find(tid);
                bool imported = st.ImportedObjects.Contains(t.Id);
                bool stale = st.UndoRestored.Contains(t.Id) || (owner != null && !owner.HelpersVisible);
                // Duplicates from an import and stale helpers brought back by Undo are removed;
                // a copied target becomes a plain point.
                if ((imported && owner != null) || stale) DeleteObject(doc, t);
                else Untag(doc, t);
            }

            st.UndoDeleted.Clear();
            st.UndoRestored.Clear();
            st.Restored.Clear();
            st.ImportedObjects.Clear();
            st.PreImportIds = null;
            ClipPlaneManager.MarkDirty(doc);   // records may have changed or been restored / removed

            if (changed.Count == 0 && !listChanged)
            {
                if (importDuplicates > 0) doc.Views.Redraw();
                return;
            }
            foreach (CameraRecord r in changed) CameraController.Commit(store, r, false);
            store.RaiseChanged();
            doc.Views.Redraw();
        }

        static bool TagIs(RhinoObject obj, Guid cameraId)
        {
            Guid id;
            return TryGetCameraId(obj, out id) && id == cameraId;
        }

        /// <summary>
        /// Finds an unowned glyph for a camera whose stored glyph id is no longer live: first a glyph this camera
        /// owned before (Undo / Redo keep object ids but can restore an outdated tag), then one tagged with its id
        /// (unless the ownership history says it belongs to another camera that still exists or can come back, or
        /// it is an import duplicate).
        /// </summary>
        static InstanceObject FindGlyphFor(DocState st, CameraStore store, List<RhinoObject> tagged, Guid cameraId, HashSet<Guid> owned)
        {
            foreach (RhinoObject o in tagged)
            {
                Guid ownerId;
                if (owned.Contains(o.Id) || RoleOf(o) != RoleCamera || !(o is InstanceObject)) continue;
                if (st.GlyphOwner.TryGetValue(o.Id, out ownerId) && ownerId == cameraId) return (InstanceObject)o;
            }
            foreach (RhinoObject o in tagged)
            {
                Guid ownerId;
                if (owned.Contains(o.Id) || RoleOf(o) != RoleCamera || !(o is InstanceObject) || !TagIs(o, cameraId)) continue;
                // An imported helper of a camera that was here before the import is a duplicate, even when that
                // camera currently has no glyph (helpers hidden); only cameras added by the import adopt.
                if (st.ImportedObjects.Contains(o.Id) && st.PreImportIds != null && st.PreImportIds.Contains(cameraId)) continue;
                if (st.GlyphOwner.TryGetValue(o.Id, out ownerId) && ownerId != cameraId
                    && (store.Find(ownerId) != null || st.Stash.ContainsKey(ownerId))) continue;
                return (InstanceObject)o;
            }
            return null;
        }

        static RhinoObject FindTagged(List<RhinoObject> tagged, Guid cameraId, string role, HashSet<Guid> owned)
        {
            foreach (RhinoObject o in tagged)
            {
                if (owned.Contains(o.Id) || RoleOf(o) != role) continue;
                if (TagIs(o, cameraId)) return o;
            }
            return null;
        }

        /// <summary>
        /// Compares the helper objects with the state PhysCam last wrote for them and applies the difference (the
        /// user's edit) to the record. Returns true when the record changed or the helpers need re-normalising.
        /// Without a remembered state (e.g. right after opening a file) the record itself is the baseline.
        /// </summary>
        static bool ApplyHelperEdit(CameraStore store, RhinoDoc doc, DocState st, CameraRecord r, InstanceObject glyph, RhinoObject target)
        {
            SolvedCamera s = CameraSolver.Solve(r);
            Point3d loc; Vector3d fwd, up;
            if (!DecodeGlyph(glyph.InstanceXform, out loc, out fwd, out up)) return true; // degenerate: just re-normalise

            Point3d baseLoc = s.Location, baseTarget = r.Target;
            Vector3d baseFwd = s.Forward, baseUp = s.Up;
            Written w;
            if (st.Written.TryGetValue(r.Id, out w))
            {
                Point3d l; Vector3d f, u;
                if (w.HasGlyph && DecodeGlyph(w.Glyph, out l, out f, out u)) { baseLoc = l; baseFwd = f; baseUp = u; }
                if (w.HasTarget) baseTarget = w.Target;
            }

            double tol = Math.Max(doc.ModelAbsoluteTolerance * 1e-2, 1e-9);
            bool moved = loc.DistanceTo(baseLoc) > tol;
            bool rotated = (fwd - baseFwd).Length > 1e-7 || (up - baseUp).Length > 1e-7;

            var tp = target == null ? null : target.Geometry as Rhino.Geometry.Point;
            bool targetMoved = tp != null && tp.Location.DistanceTo(baseTarget) > tol;

            if (!moved && !rotated && !targetMoved)
            {
                // No user edit. Do the helpers differ from the record (scaled glyph, record changed while hidden...)?
                Transform want = GlyphXform(s, store.EffectiveGlyphSize);
                return !SameXform(glyph.InstanceXform, want, tol) || (tp != null && tp.Location.DistanceTo(r.Target) > tol);
            }

            // Rigid change of the glyph frame, applied to the record. Normally the baseline frame is the record's
            // own frame, so the station simply becomes the glyph location.
            Vector3d baseRight = Vector3d.CrossProduct(baseFwd, baseUp);
            Vector3d right = Vector3d.CrossProduct(fwd, up);
            Vector3d relP = r.Position - baseLoc;
            Point3d newPosition = loc + fwd * (relP * baseFwd) + right * (relP * baseRight) + up * (relP * baseUp);
            Point3d newTarget = r.Target;
            if (targetMoved)
            {
                newTarget = r.Target + (tp.Location - baseTarget);
            }
            else if (rotated)
            {
                // The glyph was rotated: carry the target (and roll) along with it.
                Vector3d relT = r.Target - baseLoc;
                newTarget = loc + fwd * (relT * baseFwd) + right * (relT * baseRight) + up * (relT * baseUp);
                if (!r.AutoVertical)
                {
                    Vector3d newUp = fwd * (s.Up * baseFwd) + right * (s.Up * baseRight) + up * (s.Up * baseUp);
                    r.RollDegrees = CameraSolver.RollFromUp(newTarget - newPosition, r.UpVector, newUp);
                }
            }
            r.Position = newPosition;
            r.Target = newTarget;
            r.Sanitize();
            return true;
        }

        static void Retag(RhinoDoc doc, RhinoObject obj, CameraRecord r, string role)
        {
            _suppress++;
            try
            {
                ObjectAttributes a = obj.Attributes.Duplicate();
                a.SetUserString(KeyId, r.Id.ToString());
                a.SetUserString(KeyRole, role);
                a.Name = role == RoleTarget ? r.Name + ".Target" : r.Name;
                doc.Objects.ModifyAttributes(obj, a, true);
            }
            finally { _suppress--; }
        }

        static void Untag(RhinoDoc doc, RhinoObject obj)
        {
            _suppress++;
            try
            {
                ObjectAttributes a = obj.Attributes.Duplicate();
                a.DeleteUserString(KeyId);
                a.DeleteUserString(KeyRole);
                doc.Objects.ModifyAttributes(obj, a, true);
            }
            finally { _suppress--; }
        }

        /// <summary>Selects the helper objects of a camera in the document.</summary>
        public static void SelectHelpers(RhinoDoc doc, CameraRecord r)
        {
            doc.Objects.UnselectAll();
            if (FindLive(doc, r.GlyphObjectId) != null) doc.Objects.Select(r.GlyphObjectId, true);
        }
    }
}
