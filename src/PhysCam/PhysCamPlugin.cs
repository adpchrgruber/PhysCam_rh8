using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using PhysCam.Data;
using PhysCam.Display;
using PhysCam.UI;
using PhysCam.Views;
using PhysCam.Model;
using Rhino;
using Rhino.DocObjects;
using Rhino.FileIO;
using Rhino.PlugIns;
using Rhino.UI;

namespace PhysCam
{
    /// <summary>
    /// PhysCam plug-in: owns the per-document camera stores, their persistence in the .3dm, the display conduit
    /// and the idle-time reconciliation of helper objects and camera views.
    /// </summary>
    public class PhysCamPlugin : PlugIn
    {
        readonly Dictionary<uint, CameraStore> _stores = new Dictionary<uint, CameraStore>();
        readonly Stopwatch _tickClock = Stopwatch.StartNew();
        PhysCamConduit _conduit;
        long _lastTick;

        public PhysCamPlugin() { Instance = this; }

        public static PhysCamPlugin Instance { get; private set; }

        /// <summary>Load at startup so camera helpers stay live and document data is read for every file.</summary>
        public override PlugInLoadTime LoadTime { get { return PlugInLoadTime.AtStartup; } }

        protected override LoadReturnCode OnLoad(ref string errorMessage)
        {
            try
            {
                Panels.RegisterPanel(this, typeof(PhysCamPanel), "PhysCam", typeof(PhysCamPlugin).Assembly,
                    "PhysCam.EmbeddedResources.physcam.svg", PanelType.PerDoc);
            }
            catch (Exception)
            {
                Panels.RegisterPanel(this, typeof(PhysCamPanel), "PhysCam", null);
            }

            HelperManager.Attach();
            ClipPlaneManager.Attach();
            CameraHeightService.Attach();
            _conduit = new PhysCamConduit { Enabled = true };
            RhinoDoc.CloseDocument += OnCloseDocument;
            RhinoDoc.EndOpenDocument += OnEndOpenDocument;
            RhinoApp.Idle += OnIdle;
            return LoadReturnCode.Success;
        }

        // ------------------------------------------------------------------ stores

        public CameraStore GetStore(RhinoDoc doc)
        {
            if (doc == null) return null;
            CameraStore store;
            if (!_stores.TryGetValue(doc.RuntimeSerialNumber, out store))
            {
                store = new CameraStore(doc.RuntimeSerialNumber);
                _stores[doc.RuntimeSerialNumber] = store;
            }
            return store;
        }

        /// <summary>Returns the store only when it already exists (cheap; used by display code).</summary>
        public CameraStore TryGetStore(RhinoDoc doc)
        {
            if (doc == null) return null;
            CameraStore store;
            return _stores.TryGetValue(doc.RuntimeSerialNumber, out store) ? store : null;
        }

        void OnCloseDocument(object sender, DocumentEventArgs e)
        {
            _stores.Remove(e.DocumentSerialNumber);
            ViewportService.ReleaseDocument(e.DocumentSerialNumber);
        }

        void OnEndOpenDocument(object sender, DocumentOpenEventArgs e)
        {
            // Objects are loaded now: make sure records and helper objects agree (ids can change on import).
            if (e.Document != null && TryGetStore(e.Document) != null) HelperManager.MarkDirty(e.Document);
        }

        void OnIdle(object sender, EventArgs e)
        {
            long now = _tickClock.ElapsedMilliseconds;
            if (now - _lastTick < 80) return;
            _lastTick = now;
            try
            {
                HelperManager.ProcessDirty();
                ViewportService.Tick();
                ClipPlaneManager.ProcessDirty();
            }
            catch (Exception ex)
            {
                RhinoApp.WriteLine("PhysCam: " + ex.Message);
            }
        }

        // ------------------------------------------------------------------ document persistence

        /// <summary>
        /// The cameras to write for <paramref name="doc"/>: all of them, or for Export Selected / Copy only those whose
        /// camera glyph is selected. Null when there is nothing to write.
        /// </summary>
        CameraStore StoreToWrite(RhinoDoc doc, FileWriteOptions options)
        {
            CameraStore store = TryGetStore(doc);
            if (store == null || store.Cameras.Count == 0) return null;
            if (options == null || !options.WriteSelectedObjectsOnly) return store;
            var selected = new List<CameraRecord>();
            foreach (CameraRecord r in store.Cameras)
            {
                if (r.GlyphObjectId == Guid.Empty) continue;
                RhinoObject obj = doc.Objects.FindId(r.GlyphObjectId);
                if (obj != null && obj.IsSelected(false) > 0) selected.Add(r);
            }
            return selected.Count == 0 ? null : store.CopyWith(selected);
        }

        protected override bool ShouldCallWriteDocument(FileWriteOptions options)
        {
            RhinoDoc doc = options == null ? null : options.RhinoDoc;
            if (doc == null) return _stores.Values.Any(s => s.Cameras.Count > 0);   // (source document unknown: old behaviour)
            return StoreToWrite(doc, options) != null;
        }

        protected override void WriteDocument(RhinoDoc doc, BinaryArchiveWriter archive, FileWriteOptions options)
        {
            // Rhino calls this only when ShouldCallWriteDocument returned true; an empty store is still written when the
            // source document could not be determined there, so the plug-in chunk is always well formed.
            CameraStore store = StoreToWrite(doc, options) ?? new CameraStore(doc.RuntimeSerialNumber);
            StoreSerializer.Write(store, archive);
        }

        /// <summary>
        /// Open / New: the file's cameras replace the store. Import / Paste: cameras are merged (see
        /// <see cref="StoreSerializer.MergeImported"/>), scaled to this document's units. Insert (blocks) and
        /// worksession references / linked block definitions: PhysCam data is ignored.
        /// </summary>
        protected override void ReadDocument(RhinoDoc doc, BinaryArchiveReader archive, FileReadOptions options)
        {
            if (options.InsertMode) return;

            var incoming = new CameraStore(doc.RuntimeSerialNumber);
            UnitSystem sourceUnits;
            string message;
            bool ok = StoreSerializer.Read(incoming, archive, out sourceUnits, out message);
            if (!string.IsNullOrEmpty(message)) RhinoApp.WriteLine("PhysCam: " + message);
            if (!ok) return;

            if (options.ImportReferenceMode)
            {
                if (incoming.Cameras.Count > 0)
                    RhinoApp.WriteLine("PhysCam: " + incoming.Cameras.Count + " camera(s) in reference file not loaded");
                return;
            }

            CameraStore store = GetStore(doc);
            if (options.OpenMode || options.NewMode)
            {
                store.ReplaceContents(incoming);
            }
            else if (options.ImportMode)
            {
                double scale = 1.0;
                bool scaled = !(options.UseScaleGeometry && !options.ScaleGeometry);
                if (scaled && IsPlainUnit(sourceUnits) && IsPlainUnit(doc.ModelUnitSystem) && sourceUnits != doc.ModelUnitSystem)
                    scale = RhinoMath.UnitScale(sourceUnits, doc.ModelUnitSystem);
                List<CameraRecord> added = StoreSerializer.MergeImported(store, incoming, scale, doc);
                if (added.Count == 0) return;
                if (scale != 1.0)
                    RhinoApp.WriteLine("PhysCam: " + added.Count + " imported camera(s) scaled from " + sourceUnits + " to " + doc.ModelUnitSystem + ".");
            }
            else
            {
                return;   // unknown read mode: leave the document's cameras alone
            }
            HelperManager.MarkDirty(doc);
            store.RaiseChanged();
        }

        static bool IsPlainUnit(UnitSystem u)
        {
            return u != UnitSystem.None && u != UnitSystem.Unset && u != UnitSystem.CustomUnits;
        }
    }
}
