using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using PhysCam.Data;
using PhysCam.Display;
using PhysCam.Model;
using PhysCam.Rendering;
using PhysCam.Views;
using Rhino;
using Rhino.Commands;
using Rhino.Display;

namespace PhysCam
{
    /// <summary>All operations that mutate cameras go through here so helpers, viewports and the UI stay consistent.</summary>
    internal static class CameraController
    {
        /// <summary>Call after changing fields of a record.</summary>
        public static void Commit(CameraStore store, CameraRecord r, bool raiseChanged)
        {
            RhinoDoc doc = store.Document;
            if (doc == null) return;
            r.Sanitize();
            CameraHeightService.ApplyLock(doc, r);   // a locked eye height survives every edit (glyph moves, navigation, fields)
            HelperManager.SyncHelpers(store, r);
            ViewportService.RefreshCamera(store, r);
            ClipPlaneManager.Sync(doc, store);   // manual near / far clipping planes follow the camera at once
            doc.Modified = true;
            doc.Views.Redraw();
            if (raiseChanged) store.RaiseChanged();
        }

        /// <summary>
        /// Switches the projection. Going from a perspective to a parallel projection keeps the framing: the ortho width
        /// becomes the perspective frame's width at the target distance.
        /// </summary>
        public static void SetProjection(CameraRecord r, ProjectionMode mode)
        {
            if (mode == r.Projection) return;
            if (!r.IsParallel && (mode == ProjectionMode.Orthographic || mode == ProjectionMode.Oblique))
            {
                SolvedCamera s = CameraSolver.Solve(r);
                double w = (s.TanRight - s.TanLeft) * s.TargetDistance;
                if (w > 0 && !double.IsInfinity(w)) r.OrthoWidth = w;
            }
            r.Projection = mode;
        }

        /// <summary>Copies the document render resolution into a new record.</summary>
        public static void ApplyDocumentOutput(RhinoDoc doc, CameraRecord r)
        {
            Size size = doc.RenderSettings.ImageSize;
            if (doc.RenderSettings.UseViewportSize && doc.Views.ActiveView != null)
                size = doc.Views.ActiveView.ActiveViewport.Size;
            if (size.Width >= 16 && size.Height >= 16)
            {
                r.OutputWidth = size.Width;
                r.OutputHeight = size.Height;
            }
        }

        /// <summary>Creates a camera that matches the given view (perspective views) or a sensible default (parallel views).</summary>
        public static CameraRecord CreateFromView(CameraStore store, RhinoView view, string name)
        {
            RhinoDoc doc = store.Document;
            var r = new CameraRecord { Name = store.UniqueName(string.IsNullOrWhiteSpace(name) ? "PhysCam" : name) };
            ApplyDocumentOutput(doc, r);
            if (view != null)
            {
                RhinoViewport vp = view.ActiveViewport;
                if (!ViewportService.ReadFromViewport(vp, r))
                {
                    // Parallel view: place the camera at the view's camera point looking at its target.
                    r.Position = vp.CameraLocation;
                    r.Target = vp.CameraTarget;
                }
            }
            r.Sanitize();
            Add(store, r);
            return r;
        }

        public static void Add(CameraStore store, CameraRecord r)
        {
            r.Sanitize();
            store.Cameras.Add(r);
            store.SelectedCameraId = r.Id;
            Commit(store, r, true);
        }

        public static CameraRecord Duplicate(CameraStore store, CameraRecord source)
        {
            CameraRecord copy = source.CloneAsNew(store.UniqueName(source.Name + " copy"));
            Add(store, copy);
            return copy;
        }

        /// <summary>Deletes the camera. The linked Named View is preserved unless <paramref name="deleteNamedView"/> is set.</summary>
        public static void Delete(CameraStore store, CameraRecord r, bool deleteNamedView)
        {
            RhinoDoc doc = store.Document;
            if (doc == null) return;
            if (deleteNamedView && r.IsLinked)
            {
                bool nameOnly;
                int idx = NamedViewSync.FindLinked(doc, r, out nameOnly);
                if (idx >= 0 && !nameOnly) doc.NamedViews.Delete(idx);
            }
            ViewportService.ReleaseCamera(r.Id);
            HelperManager.DeleteHelperObjects(doc, r);
            store.Cameras.Remove(r);
            if (store.SelectedCameraId == r.Id) store.SelectedCameraId = Guid.Empty;
            ClipPlaneManager.Sync(doc, store);
            doc.Modified = true;
            doc.Views.Redraw();
            store.RaiseChanged();
        }

        /// <summary>Applies the camera to the view through every available renderer adapter.</summary>
        public static List<string> Activate(CameraStore store, CameraRecord r, RhinoView view)
        {
            var messages = new List<string>();
            SolvedCamera s = CameraSolver.Solve(r);
            if (s.Warning != null) messages.Add(s.Warning);
            foreach (ICameraRendererAdapter adapter in RendererAdapters.All)
            {
                if (!adapter.IsAvailable || !adapter.AppliesOnActivate(r)) continue;
                AdapterResult result = adapter.Apply(store, r, s, view);
                foreach (string m in result.Messages) messages.Add(adapter.Name + ": " + m);
            }
            store.SelectedCameraId = r.Id;
            store.RaiseChanged();
            return messages;
        }

        /// <summary>Sets the camera from the current projection of a view ("match camera to view").</summary>
        public static bool UpdateFromView(CameraStore store, CameraRecord r, RhinoView view, out string message)
        {
            message = null;
            if (view == null) { message = "No active view."; return false; }
            bool hadAuto = r.AutoVertical;
            if (!ViewportService.ReadFromViewport(view.ActiveViewport, r))
            {
                message = "The active view has no perspective or parallel projection to read.";
                return false;
            }
            if (hadAuto && !r.AutoVertical) message = "Auto-vertical was switched off because the view is not level.";
            Commit(store, r, true);
            return true;
        }

        // ------------------------------------------------------------------ undo / redo of camera records

        /// <summary>State of a camera record at one point in time. <see cref="Snapshot"/> is null when the camera did not exist.</summary>
        sealed class UndoEntry
        {
            public Guid Id;
            public int Index;
            public CameraRecord Snapshot;
        }

        sealed class UndoState
        {
            public string Description;
            public readonly List<UndoEntry> Entries = new List<UndoEntry>();
        }

        /// <summary>
        /// Makes the next change of the given cameras undoable. Camera records are not part of Rhino's undo, so this
        /// stores a snapshot of the records AS THEY ARE NOW in the undo record that is currently being recorded;
        /// Undo / Redo then restore the records together with the helper objects Rhino restores itself.
        /// Call it BEFORE modifying the records (and before <see cref="Commit"/> or <see cref="Delete"/>).
        /// Only has an effect while Rhino records undo information, i.e. inside a command or between
        /// <see cref="BeginUndoableEdit"/> and <see cref="EndUndoableEdit"/>; otherwise it returns false and the
        /// change is simply not undoable (records and helpers still stay consistent).
        /// </summary>
        public static bool RecordUndo(RhinoDoc doc, CameraStore store, string description, params CameraRecord[] records)
        {
            return AddUndoEvent(doc, store, description, records, false);
        }

        /// <summary>
        /// Like <see cref="RecordUndo"/>, for cameras that are being created: Undo removes the records again and
        /// Redo re-adds them. May be called before or after the records were added to the store.
        /// </summary>
        public static bool RecordUndoForNew(RhinoDoc doc, CameraStore store, string description, params CameraRecord[] records)
        {
            return AddUndoEvent(doc, store, description, records, true);
        }

        /// <summary>
        /// Opens a Rhino undo record for a change made outside a command (e.g. from the panel) and registers the
        /// given cameras with <see cref="RecordUndo"/>. Returns 0 when no record was started (a command is running
        /// or undo is disabled); pass the result to <see cref="EndUndoableEdit"/> after the change was committed.
        /// Every call creates one Undo step, so do not use it for continuous edits such as dragging a slider.
        /// </summary>
        public static uint BeginUndoableEdit(RhinoDoc doc, CameraStore store, string description, params CameraRecord[] records)
        {
            if (doc == null) return 0;
            uint serial = doc.BeginUndoRecord(description);
            if (serial != 0) RecordUndo(doc, store, description, records);
            return serial;
        }

        /// <summary>Closes the undo record opened by <see cref="BeginUndoableEdit"/> (no-op for 0).</summary>
        public static void EndUndoableEdit(RhinoDoc doc, uint serial)
        {
            if (doc != null && serial != 0) doc.EndUndoRecord(serial);
        }

        static bool AddUndoEvent(RhinoDoc doc, CameraStore store, string description, CameraRecord[] records, bool asAbsent)
        {
            if (doc == null || store == null || records == null || records.Length == 0) return false;
            var ids = new List<Guid>();
            foreach (CameraRecord r in records)
                if (r != null && !ids.Contains(r.Id)) ids.Add(r.Id);
            if (ids.Count == 0) return false;
            try { return doc.AddCustomUndoEvent(description, OnUndoRedo, Capture(store, description, ids, asAbsent)); }
            catch (Exception) { return false; }
        }

        static UndoState Capture(CameraStore store, string description, List<Guid> ids, bool asAbsent)
        {
            var state = new UndoState { Description = description };
            foreach (Guid id in ids)
            {
                CameraRecord r = asAbsent ? null : store.Find(id);
                state.Entries.Add(new UndoEntry
                {
                    Id = id,
                    Index = r == null ? -1 : store.Cameras.IndexOf(r),
                    Snapshot = r == null ? null : CloneRecord(r),
                });
            }
            return state;
        }

        /// <summary>
        /// Custom undo handler. Swaps the stored snapshots with the current records and registers the inverse for
        /// Redo. It must not modify the Rhino document; helpers and views are brought in line on the next idle
        /// (see <see cref="HelperManager.NotifyRecordRestored"/>).
        /// </summary>
        static void OnUndoRedo(object sender, CustomUndoEventArgs e)
        {
            var state = e.Tag as UndoState;
            RhinoDoc doc = e.Document;
            if (state == null || doc == null) return;
            CameraStore store = PhysCamPlugin.Instance.GetStore(doc);

            var ids = new List<Guid>();
            foreach (UndoEntry entry in state.Entries) ids.Add(entry.Id);
            doc.AddCustomUndoEvent(state.Description, OnUndoRedo, Capture(store, state.Description, ids, false));

            // Removals first, then restores in list order so the original positions are reproduced.
            foreach (UndoEntry entry in state.Entries)
            {
                if (entry.Snapshot != null) continue;
                CameraRecord existing = store.Find(entry.Id);
                if (existing == null) continue;
                ViewportService.ReleaseCamera(existing.Id);
                store.Cameras.Remove(existing);
                if (store.SelectedCameraId == existing.Id) store.SelectedCameraId = Guid.Empty;
                HelperManager.NotifyRecordRemoved(doc, existing.Id);
            }
            var restores = new List<UndoEntry>();
            foreach (UndoEntry entry in state.Entries)
                if (entry.Snapshot != null) restores.Add(entry);
            restores.Sort((a, b) => a.Index.CompareTo(b.Index));
            foreach (UndoEntry entry in restores)
            {
                CameraRecord existing = store.Find(entry.Id);
                if (existing != null) CopyRecord(entry.Snapshot, existing);
                else
                {
                    int index = entry.Index < 0 || entry.Index > store.Cameras.Count ? store.Cameras.Count : entry.Index;
                    store.Cameras.Insert(index, CloneRecord(entry.Snapshot));
                }
                HelperManager.NotifyRecordRestored(doc, entry.Id);
            }
        }

        /// <summary>Deep copy that keeps the identity (Id, helper ids, Named View link), unlike <see cref="CameraRecord.CloneAsNew"/>.</summary>
        static CameraRecord CloneRecord(CameraRecord source)
        {
            var copy = new CameraRecord();
            CopyRecord(source, copy);
            return copy;
        }

        /// <summary>Copies every public field (value types and strings by value, the V-Ray profile as a clone).</summary>
        static void CopyRecord(CameraRecord source, CameraRecord destination)
        {
            foreach (FieldInfo field in typeof(CameraRecord).GetFields(BindingFlags.Public | BindingFlags.Instance))
            {
                if (field.IsInitOnly || field.IsLiteral) continue;
                object value = field.GetValue(source);
                var profile = value as VRayProfile;
                if (profile != null) value = profile.Clone();
                field.SetValue(destination, value);
            }
        }
    }
}
