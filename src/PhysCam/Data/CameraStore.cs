using System;
using System.Collections.Generic;
using System.Linq;
using PhysCam.Model;
using Rhino;

namespace PhysCam.Data
{
    /// <summary>
    /// Per-document camera table plus document-level PhysCam settings. Persisted through
    /// <see cref="StoreSerializer"/> into the .3dm as plug-in document data.
    /// </summary>
    public sealed class CameraStore
    {
        readonly List<CameraRecord> _cameras = new List<CameraRecord>();

        public CameraStore(uint docSerial) { DocSerial = docSerial; }

        public uint DocSerial { get; private set; }
        public RhinoDoc Document { get { return RhinoDoc.FromRuntimeSerialNumber(DocSerial); } }

        public IList<CameraRecord> Cameras { get { return _cameras; } }

        // Document-level settings
        /// <summary>Length of the camera glyph in model units. 0 = pick a default from the model unit system.</summary>
        public double GlyphSize;
        public bool ShowSafeFrame = true;
        public bool ShowFrustums = true;
        /// <summary>When true, the near and far clipping planes are drawn inside each camera frustum (display only).</summary>
        public bool ShowClippingPlanes;
        /// <summary>When true, navigating a viewport that looks through a PhysCam moves the camera. Otherwise navigation just leaves the camera view.</summary>
        public bool NavigationEditsCamera;
        /// <summary>When true, activating a camera writes its output size into the document render settings.</summary>
        public bool ApplyOutputToRenderSettings = true;
        /// <summary>Composition guides drawn in camera views and written by the overlay export.</summary>
        public GuideSet Guides = GuideSet.None;

        /// <summary>Camera currently selected in the panel (runtime only).</summary>
        public Guid SelectedCameraId;

        /// <summary>Raised after any change to the camera list or a record.</summary>
        public event EventHandler Changed;

        public void RaiseChanged()
        {
            var h = Changed;
            if (h != null) h(this, EventArgs.Empty);
        }

        /// <summary>Replaces cameras and document settings with those of <paramref name="source"/> (used when a file is opened).</summary>
        public void ReplaceContents(CameraStore source)
        {
            _cameras.Clear();
            _cameras.AddRange(source.Cameras);
            GlyphSize = source.GlyphSize;
            ShowSafeFrame = source.ShowSafeFrame;
            ShowFrustums = source.ShowFrustums;
            ShowClippingPlanes = source.ShowClippingPlanes;
            NavigationEditsCamera = source.NavigationEditsCamera;
            ApplyOutputToRenderSettings = source.ApplyOutputToRenderSettings;
            Guides = source.Guides;
            if (Find(SelectedCameraId) == null) SelectedCameraId = Guid.Empty;
        }

        /// <summary>A store for writing: same document and settings, only the given cameras.</summary>
        public CameraStore CopyWith(IEnumerable<CameraRecord> cameras)
        {
            var c = new CameraStore(DocSerial)
            {
                GlyphSize = GlyphSize,
                ShowSafeFrame = ShowSafeFrame,
                ShowFrustums = ShowFrustums,
                ShowClippingPlanes = ShowClippingPlanes,
                NavigationEditsCamera = NavigationEditsCamera,
                ApplyOutputToRenderSettings = ApplyOutputToRenderSettings,
                Guides = Guides,
            };
            c._cameras.AddRange(cameras);
            return c;
        }

        public CameraRecord Find(Guid id)
        {
            for (int i = 0; i < _cameras.Count; i++)
                if (_cameras[i].Id == id) return _cameras[i];
            return null;
        }

        public CameraRecord FindByName(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            return _cameras.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
        }

        public CameraRecord Selected { get { return Find(SelectedCameraId); } }

        public string UniqueName(string baseName)
        {
            if (string.IsNullOrWhiteSpace(baseName)) baseName = "PhysCam";
            baseName = baseName.Trim();
            if (FindByName(baseName) == null) return baseName;
            for (int i = 2; ; i++)
            {
                string n = baseName + " " + i.ToString("00");
                if (FindByName(n) == null) return n;
            }
        }

        /// <summary>Glyph length actually used: <see cref="GlyphSize"/> when positive, otherwise <see cref="AutomaticGlyphSize"/>.</summary>
        public double EffectiveGlyphSize
        {
            get { return GlyphSize > 0 ? GlyphSize : AutomaticGlyphSize; }
        }

        /// <summary>Glyph length used when <see cref="GlyphSize"/> is 0: 0.6 m expressed in the document's model units.</summary>
        public double AutomaticGlyphSize
        {
            get
            {
                var doc = Document;
                double metres = 0.6;
                return doc != null ? metres * RhinoMath.UnitScale(UnitSystem.Meters, doc.ModelUnitSystem) : metres;
            }
        }
    }
}
