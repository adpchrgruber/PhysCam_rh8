using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Eto.Drawing;
using Eto.Forms;
using PhysCam.Data;
using PhysCam.Display;
using PhysCam.Model;
using PhysCam.Rendering;
using PhysCam.Views;
using Rhino;
using Rhino.UI;

namespace PhysCam.UI
{
    /// <summary>The dockable PhysCam panel: camera list plus the properties of the selected camera.</summary>
    [Guid("b4d6a1f3-7c2e-4f58-9a0b-5e3c8d7f6a21")]
    public class PhysCamPanel : Panel, IPanel
    {
        sealed class CameraRow
        {
            public Guid Id;
            public string Name { get; set; }
            public string State { get; set; }
        }

        static readonly string[] AspectNames = { "Custom", "16:9", "3:2", "4:3", "1:1", "4:5", "2:3", "9:16", "2:1", "2.39:1" };
        static readonly double[] AspectValues = { 0, 16.0 / 9, 3.0 / 2, 4.0 / 3, 1, 4.0 / 5, 2.0 / 3, 9.0 / 16, 2, 2.39 };

        readonly uint _docSerial;
        CameraStore _store;
        bool _loading;
        bool _refreshQueued;
        bool _closed;
        bool _subscribed;
        readonly EventHandler<DocumentEventArgs> _onActiveDocumentChanged;
        readonly EventHandler<DocumentOpenEventArgs> _onEndOpenDocument;
        readonly List<Action<CameraRecord>> _loaders = new List<Action<CameraRecord>>();
        readonly List<Control> _cameraControls = new List<Control>();

        /// <summary>A slider bound to a record value; <see cref="Field"/> is the numeric field showing the same value.</summary>
        sealed class SliderBinding
        {
            public Slider Slider;
            public NumericStepper Field;
            public Func<CameraRecord, double> Get;
            public Func<double, int> ToTick;
        }

        readonly List<SliderBinding> _sliders = new List<SliderBinding>();
        Slider _nearSlider, _farSlider;

        GridView _grid;
        TextBox _name;
        DropDown _preset, _fit, _aspectPreset;
        NumericStepper _sensorW, _sensorH, _focal, _fovH, _outW, _outH;
        Label _fovLabel, _effectiveLabel, _aspectLabel, _distanceLabel, _syncLabel, _syncDetail, _linkName, _vrayStatus, _empty;
        CheckBox _showFrustums, _showClipPlanes, _showSafeFrame, _navEdits, _applyOutput, _glyphAuto;
        NumericStepper _glyphSize;
        Slider _glyphSlider;
        DropDown _projection, _heightRef, _obliquePreset;
        NumericStepper _orthoWidth, _oblAngle, _oblDepth, _height;
        CheckBox _guideThirds, _guideCentre, _guideHorizon;
        Label _heightLabel;
        readonly List<Control> _perspectiveOnly = new List<Control>();
        readonly List<Control> _parallelOnly = new List<Control>();
        readonly List<Control> _obliqueOnly = new List<Control>();

        static readonly ProjectionMode[] ProjectionModes =
        {
            ProjectionMode.Perspective, ProjectionMode.TwoPointPerspective, ProjectionMode.Orthographic,
            ProjectionMode.Oblique, ProjectionMode.Equirectangular,
        };
        static readonly string[] ProjectionNames =
        {
            "Perspective", "Two-point perspective", "Orthographic", "Oblique", "Equirectangular (360\u00B0)",
        };
        /// <summary>Oblique presets: name, angle (direction of depth away from the camera), depth factor.</summary>
        static readonly string[] ObliqueNames = { "Custom", "Cavalier (45\u00B0, 1)", "Cabinet (45\u00B0, 0.5)", "Plan oblique (270\u00B0, 1)" };
        static readonly double[] ObliqueAngles = { 0, 45, 45, 270 };
        static readonly double[] ObliqueDepths = { 0, 1, 0.5, 1 };

        /// <summary>Glyph size slider range as factors of <see cref="CameraStore.AutomaticGlyphSize"/> (logarithmic).</summary>
        const double GlyphMinFactor = 0.05, GlyphMaxFactor = 20.0;
        const int GlyphTicks = 1000;

        public PhysCamPanel(uint documentSerialNumber)
        {
            _docSerial = documentSerialNumber;
            _onActiveDocumentChanged = (s, e) => QueueRefresh();
            _onEndOpenDocument = (s, e) => QueueRefresh();
            Build();
            Subscribe();
            AttachStore();
            RefreshAll();
        }

        public PhysCamPanel() : this(0) { }

        public static Guid PanelId { get { return typeof(PhysCamPanel).GUID; } }

        RhinoDoc Doc
        {
            get
            {
                // A per-document panel only ever shows its own document; once that is closed there is no document.
                if (_closed) return null;
                return _docSerial != 0 ? RhinoDoc.FromRuntimeSerialNumber(_docSerial) : RhinoDoc.ActiveDoc;
            }
        }

        CameraRecord Current { get { return _store == null ? null : _store.Selected; } }

        void Subscribe()
        {
            if (_subscribed) return;
            RhinoDoc.ActiveDocumentChanged += _onActiveDocumentChanged;
            RhinoDoc.EndOpenDocument += _onEndOpenDocument;
            _subscribed = true;
        }

        void Unsubscribe()
        {
            if (!_subscribed) return;
            RhinoDoc.ActiveDocumentChanged -= _onActiveDocumentChanged;
            RhinoDoc.EndOpenDocument -= _onEndOpenDocument;
            _subscribed = false;
        }

        void AttachStore()
        {
            RhinoDoc doc = Doc;
            CameraStore store = doc == null ? null : PhysCamPlugin.Instance.GetStore(doc);
            if (ReferenceEquals(store, _store)) return;
            if (_store != null) _store.Changed -= OnStoreChanged;
            _store = store;
            if (_store != null) _store.Changed += OnStoreChanged;
        }

        void OnStoreChanged(object sender, EventArgs e) { QueueRefresh(); }

        void QueueRefresh()
        {
            if (_closed || _refreshQueued) return;
            _refreshQueued = true;
            Application.Instance.AsyncInvoke(() =>
            {
                _refreshQueued = false;
                if (_closed) return;
                AttachStore();
                RefreshAll();
            });
        }

        // ------------------------------------------------------------------ IPanel

        public void PanelShown(uint documentSerialNumber, ShowPanelReason reason)
        {
            // A panel that was closed (not its document) can be shown again by Rhino.
            if (_closed && (_docSerial == 0 || RhinoDoc.FromRuntimeSerialNumber(_docSerial) != null))
            {
                _closed = false;
                Subscribe();
            }
            QueueRefresh();
        }

        public void PanelHidden(uint documentSerialNumber, ShowPanelReason reason) { }

        public void PanelClosing(uint documentSerialNumber, bool onCloseDocument)
        {
            _closed = true;
            Unsubscribe();
            if (_store != null) _store.Changed -= OnStoreChanged;
            _store = null;
        }

        // ------------------------------------------------------------------ construction helpers

        static Label Header(string text)
        {
            return new Label { Text = text, Font = SystemFonts.Bold(), VerticalAlignment = VerticalAlignment.Bottom };
        }

        static Label Caption(string text)
        {
            return new Label { Text = text, VerticalAlignment = VerticalAlignment.Center };
        }

        static Label Info()
        {
            return new Label { Text = "", Wrap = WrapMode.Word, TextColor = SystemColors.DisabledText, Width = 60 };
        }

        static Control Horizontal(params Control[] controls)
        {
            var row = new TableRow();
            foreach (Control c in controls) row.Cells.Add(new TableCell(c, true));
            return new TableLayout { Spacing = new Size(4, 0), Rows = { row } };
        }

        Button Btn(string text, string tooltip, Action action, bool needsCamera)
        {
            var b = new Button { Text = text, ToolTip = tooltip, Width = 40 };
            b.Click += (s, e) =>
            {
                try { action(); }
                catch (Exception ex) { RhinoApp.WriteLine("PhysCam: " + ex.Message); }
            };
            if (needsCamera) _cameraControls.Add(b);
            return b;
        }

        /// <summary>Numeric field bound to the selected camera.</summary>
        NumericStepper Num(double min, double max, int decimals, double step,
            Func<CameraRecord, double> get, Action<CameraRecord, double> set, bool reloadAfter)
        {
            var n = new NumericStepper { MinValue = min, MaxValue = max, DecimalPlaces = decimals, MaximumDecimalPlaces = Math.Max(decimals, 6), Increment = step, Width = 56 };
            n.ValueChanged += (s, e) =>
            {
                if (_loading) return;
                CameraRecord r = Current;
                if (r == null) return;
                set(r, n.Value);
                CommitEdit(r, reloadAfter);
            };
            _loaders.Add(r => n.Value = get(r));
            _cameraControls.Add(n);
            return n;
        }

        CheckBox Check(string text, string tooltip, Func<CameraRecord, bool> get, Action<CameraRecord, bool> set)
        {
            var c = new CheckBox { Text = text, ToolTip = tooltip };
            c.CheckedChanged += (s, e) =>
            {
                if (_loading) return;
                CameraRecord r = Current;
                if (r == null) return;
                set(r, c.Checked == true);
                CommitEdit(r, true);
            };
            _loaders.Add(r => c.Checked = get(r));
            _cameraControls.Add(c);
            return c;
        }

        /// <summary>
        /// Horizontal slider for a record value over [min, max] (logarithmic or linear, <paramref name="ticks"/> steps).
        /// Values outside the range stay possible through the numeric field; the slider then rests at its end.
        /// Dragging commits through <see cref="CommitEdit"/> without reloading the whole record.
        /// </summary>
        Slider SliderFor(NumericStepper field, double min, double max, bool log, int ticks,
            Func<CameraRecord, double> get, Action<CameraRecord, double> set, double? resetValue, string tooltip)
        {
            double lo = log ? Math.Log(min) : min, hi = log ? Math.Log(max) : max;
            Func<int, double> toValue = i =>
            {
                double v = lo + (hi - lo) * i / ticks;
                return log ? Math.Exp(v) : v;
            };
            Func<double, int> toTick = v =>
            {
                if (double.IsNaN(v)) return 0;
                double x = log ? (v > 0 ? Math.Log(v) : lo) : v;
                double f = (x - lo) / (hi - lo);
                return (int)Math.Round(Math.Max(0.0, Math.Min(1.0, f)) * ticks);
            };
            var slider = new Slider { MinValue = 0, MaxValue = ticks, TickFrequency = 0, SnapToTick = false, Width = 60, ToolTip = tooltip };
            slider.ValueChanged += (s, e) =>
            {
                if (_loading) return;
                CameraRecord r = Current;
                if (r == null) return;
                set(r, toValue(slider.Value));
                CommitEdit(r, false);
            };
            if (resetValue.HasValue)
            {
                double reset = resetValue.Value;
                slider.MouseDoubleClick += (s, e) =>
                {
                    CameraRecord r = Current;
                    if (r == null || !slider.Enabled) return;
                    set(r, reset);
                    CommitEdit(r, false);
                    e.Handled = true;
                };
            }
            _sliders.Add(new SliderBinding { Slider = slider, Field = field, Get = get, ToTick = toTick });
            _cameraControls.Add(slider);
            return slider;
        }

        /// <summary>Moves sliders and their numeric fields to the record's values (no events fire).</summary>
        void SyncSliders(CameraRecord r)
        {
            if (r == null) return;
            bool was = _loading;
            _loading = true;
            try
            {
                foreach (SliderBinding b in _sliders)
                {
                    double v = b.Get(r);
                    int tick = b.ToTick(v);
                    if (b.Slider.Value != tick) b.Slider.Value = tick;
                    if (b.Field != null && Math.Abs(b.Field.Value - v) > 1e-12) b.Field.Value = v;
                }
                _nearSlider.Enabled = _farSlider.Enabled = !r.AutoClip;
            }
            finally { _loading = was; }
        }

        CheckBox DocCheck(string text, string tooltip, Func<CameraStore, bool> get, Action<CameraStore, bool> set)
        {
            var c = new CheckBox { Text = text, ToolTip = tooltip };
            c.CheckedChanged += (s, e) =>
            {
                if (_loading || _store == null) return;
                set(_store, c.Checked == true);
                RhinoDoc doc = Doc;
                if (doc != null) { doc.Modified = true; doc.Views.Redraw(); }
            };
            return c;
        }

        // ------------------------------------------------------------------ construction

        void Build()
        {
            // ---- camera list
            _grid = new GridView { Height = 130, ShowHeader = true, AllowMultipleSelection = false };
            _grid.Columns.Add(new GridColumn { HeaderText = "Camera", DataCell = new TextBoxCell("Name"), Editable = false, Width = 110 });
            _grid.Columns.Add(new GridColumn { HeaderText = "Named View", DataCell = new TextBoxCell("State"), Editable = false, Expand = true });
            _grid.SelectionChanged += (s, e) =>
            {
                if (_loading || _store == null) return;
                var row = _grid.SelectedItem as CameraRow;
                _store.SelectedCameraId = row == null ? Guid.Empty : row.Id;
                LoadRecord();
                RhinoDoc doc = Doc;
                if (doc != null) doc.Views.Redraw();
            };
            _grid.CellDoubleClick += (s, e) => DoActivate();

            _empty = Info();
            _empty.Text = "No cameras yet. \"New\" creates a PhysCam from the active viewport.";

            Control listButtons1 = Horizontal(
                Btn("New", "Create a PhysCam from the active viewport", DoNew, false),
                Btn("Import View", "Create a PhysCam from an existing Rhino Named View", DoImport, false),
                Btn("Duplicate", "Duplicate the selected camera", DoDuplicate, true));
            Control listButtons3 = Horizontal(
                Btn("Delete", "Delete the selected camera (the linked Named View is kept by default)", DoDelete, true),
                Btn("Select", "Select the camera helper in the model", DoSelectHelper, true));
            Control listButtons2 = Horizontal(
                Btn("Look Through", "Apply this camera to the active viewport", DoActivate, true),
                Btn("Match View", "Set this camera from the active viewport's current view", DoMatchView, true));

            // ---- name
            _name = new TextBox();
            _name.LostFocus += (s, e) => CommitName();
            _name.KeyDown += (s, e) => { if (e.Key == Keys.Enter) { CommitName(); e.Handled = true; } };
            _cameraControls.Add(_name);
            _loaders.Add(r => _name.Text = r.Name);

            // ---- lens
            _preset = new DropDown();
            foreach (SensorPreset p in new[] { SensorPreset.FullFrame, SensorPreset.ApsC, SensorPreset.MediumFormat, SensorPreset.Custom })
                _preset.Items.Add(SensorPresets.DisplayName(p));
            _preset.SelectedIndexChanged += (s, e) =>
            {
                if (_loading) return;
                CameraRecord r = Current;
                if (r == null || _preset.SelectedIndex < 0) return;
                r.ApplySensorPreset((SensorPreset)_preset.SelectedIndex);
                CommitEdit(r, true);
            };
            _loaders.Add(r => _preset.SelectedIndex = (int)r.SensorPreset);
            _cameraControls.Add(_preset);

            _sensorW = Num(1, 1000, 2, 0.1, r => r.SensorWidth, (r, v) => { r.SensorWidth = v; r.SensorPreset = SensorPreset.Custom; }, true);
            _sensorH = Num(1, 1000, 2, 0.1, r => r.SensorHeight, (r, v) => { r.SensorHeight = v; r.SensorPreset = SensorPreset.Custom; }, true);

            _fit = new DropDown { ToolTip = "How the sensor is fitted to the output aspect ratio.\nWidth: sensor width is the horizontal film gate (V-Ray / Corona convention).\nHeight: sensor height is the vertical film gate.\nCrop: the frame is cropped inside the physical sensor." };
            _fit.Items.Add("Width"); _fit.Items.Add("Height"); _fit.Items.Add("Crop");
            _fit.SelectedIndexChanged += (s, e) =>
            {
                if (_loading) return;
                CameraRecord r = Current;
                if (r == null || _fit.SelectedIndex < 0) return;
                r.GateFit = (GateFit)_fit.SelectedIndex;
                CommitEdit(r, true);
            };
            _loaders.Add(r => _fit.SelectedIndex = (int)r.GateFit);
            _cameraControls.Add(_fit);

            _focal = Num(1, 5000, 2, 1, r => r.FocalLength, (r, v) => r.FocalLength = v, true);
            _fovH = Num(0.1, 175, 2, 1,
                r => CameraSolver.Solve(r).HorizontalFovDegrees,
                (r, v) => { double gw, gh; CameraSolver.EffectiveGate(r, out gw, out gh); r.FocalLength = CameraSolver.FocalFromFov(gw, v); }, true);
            _fovH.ToolTip = "Horizontal field of view. Editing it changes the focal length.";
            _perspectiveOnly.Add(_focal); _perspectiveOnly.Add(_fovH);
            _fovLabel = Info();

            NumericStepper shiftH = Num(-300, 300, 2, 1, r => r.ShiftHPercent, (r, v) => r.ShiftHPercent = v, false);
            NumericStepper shiftV = Num(-300, 300, 2, 1, r => r.ShiftVPercent, (r, v) => r.ShiftVPercent = v, false);
            shiftH.ToolTip = "Horizontal lens shift in % of the frame width. The frustum becomes asymmetric; the camera does not rotate.";
            shiftV.ToolTip = "Vertical lens shift in % of the frame height. The frustum becomes asymmetric; the camera does not rotate.";

            // Auto-verticals is the "Two-point perspective" projection (see the Projection dropdown below).
            _effectiveLabel = Info();

            // ---- projection
            _projection = new DropDown { ToolTip = "Perspective: pinhole camera, lens shift gives an asymmetric frustum.\nTwo-point perspective: levelled camera, verticals stay vertical (auto-verticals; a lens shift keeps the framing).\nOrthographic: parallel projection, Ortho width model units wide.\nOblique: parallel projection onto the film plane with depth drawn at an angle (cavalier, cabinet, plan oblique). A viewport preview: the geometry is not changed and Rhino Render shows the orthographic view.\nEquirectangular: a 360\u00B0 panorama from the camera position, written by \"360\u00B0 PNG\" / PhysCamCapture360. Looking through shows a perspective view for aiming." };
            foreach (string n in ProjectionNames) _projection.Items.Add(n);
            _projection.SelectedIndexChanged += (s, e) =>
            {
                if (_loading) return;
                CameraRecord r = Current;
                int i = _projection.SelectedIndex;
                if (r == null || i < 0) return;
                CameraController.SetProjection(r, ProjectionModes[i]);
                CommitEdit(r, true);
            };
            _loaders.Add(r => _projection.SelectedIndex = Array.IndexOf(ProjectionModes, r.Projection));
            _cameraControls.Add(_projection);

            _orthoWidth = Num(1e-6, 1e12, 3, 1, r => r.OrthoWidth, (r, v) => r.OrthoWidth = v, false);
            _orthoWidth.ToolTip = "Width of the frame in model units (orthographic and oblique), like Blender's orthographic scale.";
            _parallelOnly.Add(_orthoWidth);
            _oblAngle = Num(-360, 360, 1, 5, r => r.ObliqueAngle, (r, v) => r.ObliqueAngle = v, true);
            _oblAngle.ToolTip = "Direction, in degrees counter-clockwise from the frame's right edge, in which depth away from the camera is drawn.";
            _oblDepth = Num(0, 10, 2, 0.05, r => r.ObliqueDepth, (r, v) => r.ObliqueDepth = v, true);
            _oblDepth.ToolTip = "Drawn length of one unit of depth: 1 = cavalier, 0.5 = cabinet.";
            _obliqueOnly.Add(_oblAngle); _obliqueOnly.Add(_oblDepth);
            _obliquePreset = new DropDown { ToolTip = "Common oblique projections. Plan oblique (military): aim the camera straight down; depth (downwards) is drawn towards the bottom." };
            foreach (string n in ObliqueNames) _obliquePreset.Items.Add(n);
            _obliquePreset.SelectedIndexChanged += (s, e) =>
            {
                if (_loading) return;
                CameraRecord r = Current;
                int i = _obliquePreset.SelectedIndex;
                if (r == null || i <= 0) return;
                r.ObliqueAngle = ObliqueAngles[i];
                r.ObliqueDepth = ObliqueDepths[i];
                CommitEdit(r, true);
            };
            _loaders.Add(r =>
            {
                int match = 0;
                for (int i = 1; i < ObliqueNames.Length; i++)
                    if (Math.Abs(r.ObliqueAngle - ObliqueAngles[i]) < 1e-6 && Math.Abs(r.ObliqueDepth - ObliqueDepths[i]) < 1e-6) { match = i; break; }
                _obliquePreset.SelectedIndex = match;
            });
            _cameraControls.Add(_obliquePreset);
            _obliqueOnly.Add(_obliquePreset);

            // ---- eye height
            _height = new NumericStepper { MinValue = -1e9, MaxValue = 1e9, DecimalPlaces = 3, MaximumDecimalPlaces = 6, Increment = 0.1, Width = 56,
                ToolTip = "Eye height above the reference, along the camera's up axis. Changing it moves camera and target together (the aim is kept)." };
            _height.ValueChanged += (s, e) =>
            {
                if (_loading) return;
                CameraRecord r = Current;
                if (r == null) return;
                CameraHeightService.SetHeight(Doc, r, _height.Value);
                CommitEdit(r, true);
            };
            _cameraControls.Add(_height);
            _heightRef = new DropDown { ToolTip = "World: height above the world plane (Z = 0).\nGround: height above the first visible object straight below the camera (floor, terrain, blocks included); World when nothing is below." };
            _heightRef.Items.Add("above World"); _heightRef.Items.Add("above Ground");
            _heightRef.SelectedIndexChanged += (s, e) =>
            {
                if (_loading) return;
                CameraRecord r = Current;
                if (r == null || _heightRef.SelectedIndex < 0) return;
                r.HeightReference = (HeightReference)_heightRef.SelectedIndex;
                HeightBase hb;
                if (r.HeightLock) r.LockedHeight = CameraHeightService.HeightOf(Doc, r, out hb);   // no jump when switching
                CommitEdit(r, true);
            };
            _loaders.Add(r => _heightRef.SelectedIndex = (int)r.HeightReference);
            _cameraControls.Add(_heightRef);
            CheckBox heightLock = Check("Lock eye height", "Keep the eye height whenever the camera changes: moving the glyph, editing the position, or navigating a camera view (with \"Viewport navigation moves the camera\"). With Ground the camera follows the floor or terrain below it.",
                r => r.HeightLock, (r, v) => { r.HeightLock = v; HeightBase hb; if (v) r.LockedHeight = CameraHeightService.HeightOf(Doc, r, out hb); });
            _heightLabel = Info();

            // ---- output
            _outW = Num(16, 65536, 0, 10, r => r.OutputWidth, (r, v) => SetOutput(r, (int)Math.Round(v), true), true);
            _outH = Num(16, 65536, 0, 10, r => r.OutputHeight, (r, v) => SetOutput(r, (int)Math.Round(v), false), true);
            CheckBox lockAspect = Check("Lock aspect", "Keep the aspect ratio when changing width or height.", r => r.LockAspect, (r, v) => r.LockAspect = v);
            _aspectPreset = new DropDown();
            foreach (string a in AspectNames) _aspectPreset.Items.Add(a);
            _aspectPreset.SelectedIndexChanged += (s, e) =>
            {
                if (_loading) return;
                CameraRecord r = Current;
                int i = _aspectPreset.SelectedIndex;
                if (r == null || i <= 0) return;
                r.OutputHeight = Math.Max(16, (int)Math.Round(r.OutputWidth / AspectValues[i]));
                CommitEdit(r, true);
            };
            _loaders.Add(r =>
            {
                int match = 0;
                for (int i = 1; i < AspectValues.Length; i++)
                    if (Math.Abs(r.OutputAspect - AspectValues[i]) < 0.002) { match = i; break; }
                _aspectPreset.SelectedIndex = match;
            });
            _cameraControls.Add(_aspectPreset);
            _aspectLabel = Info();

            // ---- transform
            NumericStepper px = Num(-1e9, 1e9, 3, 0.1, r => r.Position.X, (r, v) => r.Position = new Rhino.Geometry.Point3d(v, r.Position.Y, r.Position.Z), false);
            NumericStepper py = Num(-1e9, 1e9, 3, 0.1, r => r.Position.Y, (r, v) => r.Position = new Rhino.Geometry.Point3d(r.Position.X, v, r.Position.Z), false);
            NumericStepper pz = Num(-1e9, 1e9, 3, 0.1, r => r.Position.Z, (r, v) => r.Position = new Rhino.Geometry.Point3d(r.Position.X, r.Position.Y, v), false);
            NumericStepper tx = Num(-1e9, 1e9, 3, 0.1, r => r.Target.X, (r, v) => r.Target = new Rhino.Geometry.Point3d(v, r.Target.Y, r.Target.Z), false);
            NumericStepper ty = Num(-1e9, 1e9, 3, 0.1, r => r.Target.Y, (r, v) => r.Target = new Rhino.Geometry.Point3d(r.Target.X, v, r.Target.Z), false);
            NumericStepper tz = Num(-1e9, 1e9, 3, 0.1, r => r.Target.Z, (r, v) => r.Target = new Rhino.Geometry.Point3d(r.Target.X, r.Target.Y, v), false);
            NumericStepper roll = Num(-180, 180, 2, 1, r => r.RollDegrees, (r, v) => r.RollDegrees = v, false);
            roll.ToolTip = "Roll around the view direction. Ignored while auto verticals is on.";
            _distanceLabel = Info();
            CheckBox helpers = Check("Show helpers in model", "Camera glyph, target point and frustum in model space.", r => r.HelpersVisible, (r, v) => r.HelpersVisible = v);

            // ---- clipping
            CheckBox autoClip = Check("Automatic", "On: nothing is clipped (Rhino fits its own near / far to the scene).\nOff: Near / Far are measured from the camera along its view axis. While a viewport looks through this camera, PhysCam adds two hidden clipping-plane objects on the \"PhysCam\" layer that clip that viewport and Rhino Render (Raytraced / Cycles). Renderer adapters (V-Ray) receive the same values.", r => r.AutoClip, (r, v) => r.AutoClip = v);
            NumericStepper near = Num(1e-6, 1e9, 3, 0.1, r => r.NearClip, (r, v) => r.NearClip = v, false);
            NumericStepper far = Num(1e-6, 1e12, 3, 10, r => r.FarClip, (r, v) => r.FarClip = v, false);

            // ---- named view
            _syncLabel = new Label { Text = "", Font = SystemFonts.Bold() };
            _linkName = Info();
            _syncDetail = Info();
            Control nvButtons1 = Horizontal(
                Btn("Create", "Create a new Rhino Named View from this camera and link it", DoCreateNamedView, true),
                Btn("Push", "PhysCam -> Named View: overwrite the linked Named View with this camera", DoPush, true),
                Btn("Pull", "Named View -> PhysCam: set this camera from the linked Named View", DoPull, true));
            Control nvButtons2 = Horizontal(
                Btn("Relink...", "Link this camera to another existing Named View (nothing is overwritten)", DoRelink, true),
                Btn("Detach", "Remove the link. The Named View is kept.", DoDetach, true),
                Btn("Audit All", "Re-check every camera against its Named View and report the result", DoAudit, false));

            // ---- V-Ray
            _vrayStatus = Info();
            CheckBox vrayEnabled = Check("Use V-Ray profile", "Store V-Ray physical camera settings with this camera.", r => r.VRay.Enabled, (r, v) => r.VRay.Enabled = v);
            NumericStepper fnum = Num(0.5, 128, 2, 0.5, r => r.VRay.FNumber, (r, v) => r.VRay.FNumber = v, false);
            NumericStepper shutter = Num(0.001, 100000, 2, 10, r => r.VRay.ShutterSpeed, (r, v) => r.VRay.ShutterSpeed = v, false);
            NumericStepper iso = Num(1, 1000000, 0, 50, r => r.VRay.Iso, (r, v) => r.VRay.Iso = v, false);
            CheckBox dof = Check("Depth of field", null, r => r.VRay.DepthOfField, (r, v) => r.VRay.DepthOfField = v);
            CheckBox focus = Check("Focus on target", "Focus distance = distance from camera to target helper.", r => r.VRay.FocusOnTarget, (r, v) => r.VRay.FocusOnTarget = v);
            CheckBox vrayAuto = Check("Apply on Look Through", "Send these settings to V-Ray whenever the camera is activated.", r => r.VRay.ApplyOnActivate, (r, v) => r.VRay.ApplyOnActivate = v);
            Control vrayButtons = Horizontal(
                Btn("Apply to V-Ray", "Write the camera settings to the V-Ray scene through its scripting interface", DoVRayApply, true),
                Btn("Probe", "List the camera parameters V-Ray exposes in this session (for the compatibility report)", DoVRayProbe, false));

            // ---- display (document settings)
            _showFrustums = DocCheck("Show frustums", "Draw camera frustums and target lines in model space.", s => s.ShowFrustums, (s, v) => s.ShowFrustums = v);
            _showClipPlanes = DocCheck("Show clipping planes", "Draw the near plane (filled) and far plane (outline) inside each frustum, at the camera's clipping distances (manual values, or PhysCam's automatic estimate, which clips nothing). Very distant far planes are drawn clamped (dashed).", s => s.ShowClippingPlanes, (s, v) => s.ShowClippingPlanes = v);
            _showSafeFrame = DocCheck("Show safe frame in camera views", "Overlay the output frame in viewports that look through a PhysCam.", s => s.ShowSafeFrame, (s, v) => s.ShowSafeFrame = v);
            _navEdits = DocCheck("Viewport navigation moves the camera", "On: orbiting / panning a camera view moves the PhysCam (also when another view is restored into that viewport).\nOff: navigating just leaves the camera view; the camera is unchanged.", s => s.NavigationEditsCamera, (s, v) => s.NavigationEditsCamera = v);
            _applyOutput = DocCheck("Set render resolution on Look Through", "Write the camera's output size into Rhino's render settings when the camera is activated.", s => s.ApplyOutputToRenderSettings, (s, v) => s.ApplyOutputToRenderSettings = v);
            _guideThirds = GuideCheck("Thirds", "Rule-of-thirds lines in camera views and the overlay PNG.", GuideSet.Thirds);
            _guideCentre = GuideCheck("Centre", "Centre mark in camera views and the overlay PNG.", GuideSet.Centre);
            _guideHorizon = GuideCheck("Horizon", "The horizon: where the eye-level plane meets the frame (perspective projections).", GuideSet.Horizon);
            _glyphAuto = new CheckBox { Text = "Auto", ToolTip = "Automatic glyph size (0.6 m in model units)." };
            _glyphAuto.CheckedChanged += (s, e) =>
            {
                if (_loading || _store == null) return;
                // Unchecking keeps the current size, now as an explicit value.
                _store.GlyphSize = _glyphAuto.Checked == true ? 0.0 : _store.AutomaticGlyphSize;
                ApplyGlyphSize();
            };
            _glyphSize = new NumericStepper { Width = 56, MinValue = 1e-6, MaxValue = 1e9, DecimalPlaces = 3, MaximumDecimalPlaces = 6, Increment = 0.1, ToolTip = "Length of the camera glyph in model units. Editing it turns Auto off." };
            _glyphSize.ValueChanged += (s, e) =>
            {
                if (_loading || _store == null || !(_glyphSize.Value > 0)) return;
                _store.GlyphSize = _glyphSize.Value;
                ApplyGlyphSize();
            };
            _glyphSlider = new Slider { MinValue = 0, MaxValue = GlyphTicks, TickFrequency = 0, SnapToTick = false, Width = 60,
                ToolTip = "Camera glyph size " + GlyphMinFactor + "x - " + GlyphMaxFactor + "x of the automatic size (logarithmic). Double-click for Auto." };
            _glyphSlider.ValueChanged += (s, e) =>
            {
                if (_loading || _store == null) return;
                double lo = Math.Log(GlyphMinFactor), hi = Math.Log(GlyphMaxFactor);
                _store.GlyphSize = _store.AutomaticGlyphSize * Math.Exp(lo + (hi - lo) * _glyphSlider.Value / GlyphTicks);
                ApplyGlyphSize();
            };
            _glyphSlider.MouseDoubleClick += (s, e) =>
            {
                if (_store == null) return;
                _store.GlyphSize = 0.0;
                ApplyGlyphSize();
                e.Handled = true;
            };

            // ---- sliders (two-way bound to the same record values as the fields above them)
            Slider focalSlider = SliderFor(_focal, 8, 600, true, 1000, r => r.FocalLength, (r, v) => r.FocalLength = v, null,
                "Focal length 8 - 600 mm (logarithmic). Type into the field for values outside this range.");
            Slider shiftHSlider = SliderFor(shiftH, -100, 100, false, 400, r => r.ShiftHPercent, (r, v) => r.ShiftHPercent = v, 0.0,
                "Horizontal shift -100 .. +100 %. Double-click to reset to 0.");
            Slider shiftVSlider = SliderFor(shiftV, -100, 100, false, 400, r => r.ShiftVPercent, (r, v) => r.ShiftVPercent = v, 0.0,
                "Vertical shift -100 .. +100 %. Double-click to reset to 0.");
            Slider rollSlider = SliderFor(roll, -180, 180, false, 720, r => r.RollDegrees, (r, v) => r.RollDegrees = v, 0.0,
                "Roll -180 .. +180 deg. Double-click to reset to 0.");
            _nearSlider = SliderFor(near, 1e-3, 1e6, true, 1000, r => r.NearClip,
                (r, v) => { r.NearClip = v; if (!(r.FarClip > v)) r.FarClip = v * 1.001; }, null,
                "Near clipping 0.001 - 1,000,000 model units from the camera (logarithmic). Hides everything closer than this in camera views and renders. Off while clipping is automatic.");
            _farSlider = SliderFor(far, 1e-3, 1e6, true, 1000, r => r.FarClip,
                (r, v) => { r.FarClip = v; if (!(v > r.NearClip)) r.NearClip = v / 1.001; }, null,
                "Far clipping 0.001 - 1,000,000 model units from the camera (logarithmic). Hides everything farther than this in camera views and renders. Off while clipping is automatic.");

            // ---- layout
            var t = new TableLayout { Padding = new Padding(8), Spacing = new Size(6, 5) };
            Func<TableLayout> section = () => new TableLayout { Spacing = new Size(6, 5) };
            Action<TableLayout, Control> add = (tl, c) => tl.Rows.Add(new TableRow(new TableCell(c, true)));
            Action<TableLayout, string, Control> addRow = (tl, label, c) => add(tl, new TableLayout
            {
                Spacing = new Size(6, 0),
                Rows = { new TableRow(new TableCell(new Panel { Content = Caption(label), Width = 76 }), new TableCell(c, true)) }
            });
            Action<Control> full = c => add(t, c);
            Action<string, Control> row = (label, c) => addRow(t, label, c);
            Action<string, TableLayout> collapsed = (title, body) => full(new Expander { Header = Header(title), Expanded = false, Content = body });

            full(_grid);
            full(_empty);
            full(listButtons1);
            full(listButtons2);
            full(listButtons3);

            full(Header("Camera"));
            row("Name", _name);
            row("Position", Horizontal(px, py, pz));
            row("Target", Horizontal(tx, ty, tz));
            row("Roll (deg)", roll);
            row("", rollSlider);
            full(_distanceLabel);
            row("Eye height", Horizontal(_height, _heightRef));
            full(heightLock);
            full(_heightLabel);
            full(helpers);

            full(Header("Lens"));
            row("Projection", _projection);
            row("Sensor", _preset);
            row("Size (mm)", Horizontal(_sensorW, _sensorH));
            row("Fit", _fit);
            row("Focal (mm)", _focal);
            row("", focalSlider);
            row("FOV H (deg)", _fovH);
            full(_fovLabel);
            row("Shift H / V %", Horizontal(shiftH, shiftV));
            row("Shift H", shiftHSlider);
            row("Shift V", shiftVSlider);
            row("Ortho width", _orthoWidth);
            row("Oblique", Horizontal(_oblAngle, _oblDepth));
            row("Preset", _obliquePreset);
            full(_effectiveLabel);

            full(Header("Output"));
            row("Size (px)", Horizontal(_outW, _outH));
            row("Aspect", Horizontal(_aspectPreset, lockAspect));
            full(_aspectLabel);

            full(Header("Rhino Named View"));
            full(_syncLabel);
            full(_linkName);
            full(_syncDetail);
            full(nvButtons1);
            full(nvButtons2);

            TableLayout clip = section();
            add(clip, autoClip);
            addRow(clip, "Near / Far", Horizontal(near, far));
            addRow(clip, "Near", _nearSlider);
            addRow(clip, "Far", _farSlider);
            collapsed("Clipping", clip);

            TableLayout vray = section();
            add(vray, _vrayStatus);
            add(vray, vrayEnabled);
            addRow(vray, "f-number", fnum);
            addRow(vray, "Shutter 1/s", shutter);
            addRow(vray, "ISO", iso);
            add(vray, Horizontal(dof, focus));
            add(vray, vrayAuto);
            add(vray, vrayButtons);
            collapsed("V-Ray (experimental)", vray);

            TableLayout export = section();
            add(export, Info());
            ((Label)export.Rows[0].Cells[0].Control).Text = "Overlay: guides, frame and camera info as a transparent PNG of the output size, to lay over a render.\n360\u00B0: an equirectangular panorama from the camera position, captured in the active viewport's display mode.";
            add(export, Horizontal(
                Btn("Overlay PNG...", "Save the overlay (composition guides, frame border, camera info band) as a transparent PNG", DoExportOverlay, true),
                Btn("360\u00B0 PNG...", "Capture a 360 x 180 degree equirectangular panorama from the camera position", DoExport360, true)));
            collapsed("Export images", export);

            TableLayout display = section();
            add(display, Caption("Composition guides"));
            add(display, Horizontal(_guideThirds, _guideCentre, _guideHorizon));
            add(display, _showFrustums);
            add(display, _showClipPlanes);
            add(display, _showSafeFrame);
            add(display, _applyOutput);
            add(display, _navEdits);
            add(display, Caption("Camera glyph size (model units)"));
            add(display, Horizontal(_glyphAuto, _glyphSize));
            add(display, _glyphSlider);
            collapsed("Display (document)", display);
            t.Rows.Add(new TableRow { ScaleHeight = true });

            Content = new Scrollable { Content = t, Border = BorderType.None, ExpandContentWidth = true, ExpandContentHeight = false };
            MinimumSize = new Size(240, 200);
        }

        static void SetOutput(CameraRecord r, int value, bool isWidth)
        {
            double aspect = r.OutputAspect;
            value = Math.Max(16, value);
            if (isWidth)
            {
                r.OutputWidth = value;
                if (r.LockAspect) r.OutputHeight = Math.Max(16, (int)Math.Round(value / aspect));
            }
            else
            {
                r.OutputHeight = value;
                if (r.LockAspect) r.OutputWidth = Math.Max(16, (int)Math.Round(value * aspect));
            }
        }

        CheckBox GuideCheck(string text, string tooltip, GuideSet flag)
        {
            var c = new CheckBox { Text = text, ToolTip = tooltip };
            c.CheckedChanged += (s, e) =>
            {
                if (_loading || _store == null) return;
                _store.Guides = c.Checked == true ? _store.Guides | flag : _store.Guides & ~flag;
                RhinoDoc doc = Doc;
                if (doc != null) { doc.Modified = true; doc.Views.Redraw(); }
            };
            return c;
        }

        string AskSavePath(string title, string fileName)
        {
            var dialog = new Eto.Forms.SaveFileDialog { Title = title, FileName = fileName };
            dialog.Filters.Add(new FileFilter("PNG image", ".png"));
            if (dialog.ShowDialog(this) != DialogResult.Ok || string.IsNullOrEmpty(dialog.FileName)) return null;
            string path = dialog.FileName;
            return path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? path : path + ".png";
        }

        void DoExportOverlay()
        {
            CameraRecord r = Current;
            RhinoDoc doc = Doc;
            if (r == null || doc == null) return;
            string path = AskSavePath("Save camera overlay", r.Name + " overlay.png");
            if (path == null) return;
            ImageExports.WriteOverlay(doc, r, _store.Guides, true, true, path);
            Say("Overlay saved: " + path);
        }

        void DoExport360()
        {
            CameraRecord r = Current;
            RhinoDoc doc = Doc;
            if (r == null || doc == null) return;
            string path = AskSavePath("Save 360\u00B0 panorama", r.Name + " 360.png");
            if (path == null) return;
            string message;
            if (ImageExports.WritePanorama(doc, doc.Views.ActiveView, r, 4096, path, out message)) Say("360\u00B0 panorama saved: " + path);
            else Dialogs.ShowMessage(message, "PhysCam");
        }

        // ------------------------------------------------------------------ refresh

        void CommitEdit(CameraRecord r, bool reload)
        {
            if (_store == null) return;
            CameraController.Commit(_store, r, false);
            if (reload) LoadRecord();
            else { SyncSliders(r); UpdateReadouts(); }
            UpdateRows();
        }

        void CommitName()
        {
            if (_loading) return;
            CameraRecord r = Current;
            if (r == null) return;
            string name = (_name.Text ?? "").Trim();
            if (name.Length == 0 || name == r.Name) { _name.Text = r.Name; return; }
            CameraRecord other = _store.FindByName(name);
            if (other != null && other != r) name = _store.UniqueName(name);
            r.Name = name;
            CommitEdit(r, true);
        }

        void RefreshAll()
        {
            if (_closed) return;
            if (_store == null) { AttachStore(); if (_store == null) return; }
            UpdateRows();
            LoadRecord();
        }

        void UpdateRows()
        {
            if (_store == null) return;
            RhinoDoc doc = Doc;
            _loading = true;
            try
            {
                var rows = new List<CameraRow>();
                foreach (CameraRecord r in _store.Cameras)
                {
                    string detail;
                    SyncState state = doc == null ? SyncState.NotLinked : NamedViewSync.Evaluate(doc, r, out detail);
                    rows.Add(new CameraRow { Id = r.Id, Name = r.Name, State = state == SyncState.NotLinked ? "-" : NamedViewSync.Describe(state) });
                }
                var existing = _grid.DataStore as List<CameraRow>;
                bool same = existing != null && existing.Count == rows.Count;
                for (int i = 0; same && i < rows.Count; i++)
                    same = existing[i].Id == rows[i].Id && existing[i].Name == rows[i].Name && existing[i].State == rows[i].State;
                if (!same) _grid.DataStore = rows;

                int index = rows.FindIndex(x => x.Id == _store.SelectedCameraId);
                if (index >= 0) { if (!_grid.SelectedRows.Contains(index)) _grid.SelectRow(index); }
                else _grid.UnselectAll();
                _empty.Visible = rows.Count == 0;
            }
            finally { _loading = false; }
        }

        void LoadRecord()
        {
            if (_store == null) return;
            CameraRecord r = Current;
            _loading = true;
            try
            {
                foreach (Control c in _cameraControls) c.Enabled = r != null;
                if (r != null)
                {
                    foreach (Action<CameraRecord> load in _loaders) load(r);
                    SyncSliders(r);
                }
                _showFrustums.Checked = _store.ShowFrustums;
                _showClipPlanes.Checked = _store.ShowClippingPlanes;
                _showSafeFrame.Checked = _store.ShowSafeFrame;
                _navEdits.Checked = _store.NavigationEditsCamera;
                _applyOutput.Checked = _store.ApplyOutputToRenderSettings;
                _guideThirds.Checked = (_store.Guides & GuideSet.Thirds) != 0;
                _guideCentre.Checked = (_store.Guides & GuideSet.Centre) != 0;
                _guideHorizon.Checked = (_store.Guides & GuideSet.Horizon) != 0;
            }
            finally { _loading = false; }
            SyncGlyphControls();
            UpdateReadouts();
        }

        /// <summary>Pushes a changed glyph size to the helper objects, marks the document modified and redraws.</summary>
        void ApplyGlyphSize()
        {
            if (_store == null) return;
            HelperManager.SyncAll(_store);
            RhinoDoc doc = Doc;
            if (doc != null) { doc.Modified = true; doc.Views.Redraw(); }
            SyncGlyphControls();
        }

        /// <summary>Moves the glyph Auto box, field (effective size) and slider to the store's values (no events fire).</summary>
        void SyncGlyphControls()
        {
            if (_store == null) return;
            bool was = _loading;
            _loading = true;
            try
            {
                double auto = _store.AutomaticGlyphSize;
                double size = _store.EffectiveGlyphSize;
                bool isAuto = !(_store.GlyphSize > 0);
                if (_glyphAuto.Checked != isAuto) _glyphAuto.Checked = isAuto;
                if (auto > 0) _glyphSize.Increment = auto * 0.05;
                if (Math.Abs(_glyphSize.Value - size) > 1e-12) _glyphSize.Value = size;
                double lo = Math.Log(GlyphMinFactor), hi = Math.Log(GlyphMaxFactor);
                double f = auto > 0 && size > 0 ? (Math.Log(size / auto) - lo) / (hi - lo) : 0.5;
                int tick = (int)Math.Round(Math.Max(0.0, Math.Min(1.0, f)) * GlyphTicks);
                if (_glyphSlider.Value != tick) _glyphSlider.Value = tick;
            }
            finally { _loading = was; }
        }

        void UpdateReadouts()
        {
            _vrayStatus.Text = RendererAdapters.VRay.Status;
            CameraRecord r = Current;
            RhinoDoc doc = Doc;
            if (r == null || doc == null)
            {
                _fovLabel.Text = _effectiveLabel.Text = _aspectLabel.Text = _distanceLabel.Text = _syncDetail.Text = _linkName.Text = "";
                _syncLabel.Text = _store != null && _store.Cameras.Count > 0 ? "Select a camera" : "";
                return;
            }
            SolvedCamera s = CameraSolver.Solve(r);
            _fovLabel.Text = "FOV  H " + s.HorizontalFovDegrees.ToString("0.00") + "°   V " + s.VerticalFovDegrees.ToString("0.00")
                + "°     effective gate " + s.GateWidth.ToString("0.##") + " x " + s.GateHeight.ToString("0.##") + " mm";
            if (s.Warning != null) _effectiveLabel.Text = s.Warning;
            else if (s.AutoVerticalApplied)
                _effectiveLabel.Text = "Levelled. Effective shift  H " + s.EffectiveShiftHPercent.ToString("+0.00;-0.00;0.00") + "%   V "
                    + s.EffectiveShiftVPercent.ToString("+0.00;-0.00;0.00") + "%  (lens shift, not optical tilt)";
            else _effectiveLabel.Text = "";
            if (s.RhinoRenderLimitation != null)
                _effectiveLabel.Text = (_effectiveLabel.Text.Length > 0 ? _effectiveLabel.Text + "\n" : "") + "\u26A0 " + s.RhinoRenderLimitation;
            if (s.IsParallel)
                _fovLabel.Text = "Parallel projection: frame " + (s.TanRight - s.TanLeft).ToString("0.###") + " x " + (s.TanTop - s.TanBottom).ToString("0.###") + " model units";
            foreach (Control c in _perspectiveOnly) c.Enabled = !r.IsParallel;
            foreach (Control c in _parallelOnly) c.Enabled = r.IsParallel;
            foreach (Control c in _obliqueOnly) c.Enabled = r.Projection == ProjectionMode.Oblique;

            HeightBase hb;
            double height = CameraHeightService.HeightOf(doc, r, out hb);
            _loading = true;
            try { if (Math.Abs(_height.Value - height) > 1e-9) _height.Value = height; }
            finally { _loading = false; }
            _heightLabel.Text = r.HeightReference == HeightReference.Ground && hb.Used != HeightReference.Ground
                ? "Nothing visible below the camera: measured from the world plane."
                : hb.Used == HeightReference.Ground
                    ? "Ground at level " + hb.Level.ToString("0.###") + (r.HeightLock ? "; locked at " + r.LockedHeight.ToString("0.###") : "")
                    : (r.HeightLock ? "Locked at " + r.LockedHeight.ToString("0.###") : "");
            _aspectLabel.Text = "Aspect " + r.OutputAspect.ToString("0.000") + " : 1";
            _distanceLabel.Text = "Target distance " + r.TargetDistance.ToString("0.###");

            _loading = true;
            try { if (Math.Abs(_fovH.Value - s.HorizontalFovDegrees) > 0.005) _fovH.Value = s.HorizontalFovDegrees; }
            finally { _loading = false; }

            string detail;
            SyncState state = NamedViewSync.Evaluate(doc, r, out detail);
            _syncLabel.Text = NamedViewSync.Describe(state);
            _linkName.Text = r.IsLinked ? "Linked to: " + r.LinkedViewName : "This camera has no Named View.";
            _syncDetail.Text = detail ?? "";
        }

        // ------------------------------------------------------------------ actions

        static bool Confirm(string text)
        {
            return Dialogs.ShowMessage(text, "PhysCam", ShowMessageButton.YesNo, ShowMessageIcon.Question) == ShowMessageResult.Yes;
        }

        static void Say(string text)
        {
            if (!string.IsNullOrEmpty(text)) RhinoApp.WriteLine("PhysCam: " + text);
        }

        string PickNamedView(string title)
        {
            RhinoDoc doc = Doc;
            if (doc == null) return null;
            List<string> names = NamedViewSync.ViewNames(doc);
            if (names.Count == 0)
            {
                Dialogs.ShowMessage("This document has no Named Views.", "PhysCam");
                return null;
            }
            var dialog = new Dialog<string> { Title = title, Padding = new Padding(10), Resizable = true };
            var list = new ListBox { Size = new Size(280, 240) };
            foreach (string n in names) list.Items.Add(n);
            list.SelectedIndex = 0;
            var ok = new Button { Text = "OK" };
            var cancel = new Button { Text = "Cancel" };
            ok.Click += (s, e) => dialog.Close(list.SelectedIndex >= 0 ? names[list.SelectedIndex] : null);
            cancel.Click += (s, e) => dialog.Close(null);
            list.MouseDoubleClick += (s, e) => { if (list.SelectedIndex >= 0) dialog.Close(names[list.SelectedIndex]); };
            dialog.DefaultButton = ok;
            dialog.AbortButton = cancel;
            dialog.Content = new TableLayout
            {
                Spacing = new Size(6, 8),
                Rows = { new TableRow(list) { ScaleHeight = true }, new TableRow(new TableLayout { Spacing = new Size(6, 0), Rows = { new TableRow(null, ok, cancel) } }) }
            };
            return dialog.ShowModal(RhinoEtoApp.MainWindow);
        }

        void DoNew()
        {
            RhinoDoc doc = Doc;
            if (doc == null || _store == null) return;
            CameraRecord r = CameraController.CreateFromView(_store, doc.Views.ActiveView, "PhysCam");
            Say("created \"" + r.Name + "\" from the active viewport.");
        }

        void DoImport()
        {
            if (_store == null) return;
            string name = PickNamedView("Import Named View as PhysCam");
            if (name == null) return;
            string message;
            CameraRecord r = NamedViewSync.Import(_store, name, out message);
            Say(message);
            if (r == null) { if (message != null) Dialogs.ShowMessage(message, "PhysCam"); return; }
            CameraController.Add(_store, r);
        }

        void DoDuplicate()
        {
            CameraRecord r = Current;
            if (r != null) CameraController.Duplicate(_store, r);
        }

        void DoDelete()
        {
            CameraRecord r = Current;
            RhinoDoc doc = Doc;
            if (r == null || doc == null) return;
            bool alsoView = false;
            var dialog = new Dialog<bool> { Title = "Delete PhysCam", Padding = new Padding(12) };
            var check = new CheckBox { Text = "Also delete the linked Named View \"" + r.LinkedViewName + "\"", Checked = false, Visible = r.IsLinked };
            var ok = new Button { Text = "Delete" };
            var cancel = new Button { Text = "Cancel" };
            ok.Click += (s, e) => { alsoView = check.Checked == true; dialog.Close(true); };
            cancel.Click += (s, e) => dialog.Close(false);
            dialog.DefaultButton = ok;
            dialog.AbortButton = cancel;
            dialog.Content = new TableLayout
            {
                Spacing = new Size(6, 10),
                Rows =
                {
                    new Label { Text = "Delete camera \"" + r.Name + "\"?" + (r.IsLinked ? "\nIts Named View is kept unless you tick the box." : "") },
                    check,
                    new TableLayout { Spacing = new Size(6, 0), Rows = { new TableRow(null, ok, cancel) } }
                }
            };
            if (!dialog.ShowModal(RhinoEtoApp.MainWindow)) return;
            CameraController.Delete(_store, r, alsoView);
        }

        void DoActivate()
        {
            CameraRecord r = Current;
            RhinoDoc doc = Doc;
            if (r == null || doc == null) return;
            foreach (string m in CameraController.Activate(_store, r, doc.Views.ActiveView)) Say(m);
        }

        void DoMatchView()
        {
            CameraRecord r = Current;
            RhinoDoc doc = Doc;
            if (r == null || doc == null) return;
            string message;
            if (!CameraController.UpdateFromView(_store, r, doc.Views.ActiveView, out message) && message != null)
                Dialogs.ShowMessage(message, "PhysCam");
            else Say(message);
        }

        void DoSelectHelper()
        {
            CameraRecord r = Current;
            RhinoDoc doc = Doc;
            if (r == null || doc == null) return;
            if (!r.HelpersVisible) { r.HelpersVisible = true; CommitEdit(r, true); }
            HelperManager.SelectHelpers(doc, r);
            doc.Views.Redraw();
        }

        void AfterLinkChange(CameraRecord r, string message)
        {
            Say(message);
            RhinoDoc doc = Doc;
            if (doc != null) doc.Modified = true;
            CameraController.Commit(_store, r, false);
            UpdateRows();
            LoadRecord();
        }

        void DoCreateNamedView()
        {
            CameraRecord r = Current;
            RhinoDoc doc = Doc;
            if (r == null || doc == null) return;
            if (r.IsLinked)
            {
                string d;
                SyncState state = NamedViewSync.Evaluate(doc, r, out d);
                if (state != SyncState.NamedViewMissing &&
                    !Confirm("This camera is already linked to \"" + r.LinkedViewName + "\".\nCreate a new Named View and link to that instead? The existing Named View is kept."))
                    return;
            }
            string message;
            if (NamedViewSync.CreateLinked(_store, r, out message)) Say("created Named View \"" + r.LinkedViewName + "\".");
            else if (message != null) Dialogs.ShowMessage(message, "PhysCam");
            AfterLinkChange(r, message);
        }

        void DoPush()
        {
            CameraRecord r = Current;
            RhinoDoc doc = Doc;
            if (r == null || doc == null) return;
            string detail;
            SyncState state = NamedViewSync.Evaluate(doc, r, out detail);
            switch (state)
            {
                case SyncState.NotLinked:
                case SyncState.NamedViewMissing:
                    Dialogs.ShowMessage("There is no Named View to push to. Use \"Create\" or \"Relink...\" first.", "PhysCam");
                    return;
                case SyncState.InSync:
                    Say("already in sync.");
                    return;
            }
            // Refuse before asking anything when the write would hit a Named View that is not this camera's
            // (duplicate Named View names, or a Named View linked to another camera). "Camera changed" then writes
            // without confirmation: the Named View is unchanged since the last sync.
            bool nameOnly;
            int idx = NamedViewSync.FindLinked(doc, r, out nameOnly);
            string blocked;
            if (idx >= 0 && !NamedViewSync.CanWriteNamedView(_store, r, doc.NamedViews[idx].Name, out blocked))
            {
                Dialogs.ShowMessage(blocked, "PhysCam");
                return;
            }
            switch (state)
            {
                case SyncState.NamedViewChangedExternally:
                case SyncState.LinkUnresolved:
                    if (!Confirm(detail + "\n\nOverwrite Named View \"" + r.LinkedViewName + "\" with this camera?")) return;
                    break;
            }
            string message;
            if (!NamedViewSync.Push(_store, r, out message) && message != null) Dialogs.ShowMessage(message, "PhysCam");
            AfterLinkChange(r, message);
        }

        void DoPull()
        {
            CameraRecord r = Current;
            RhinoDoc doc = Doc;
            if (r == null || doc == null) return;
            string detail;
            SyncState state = NamedViewSync.Evaluate(doc, r, out detail);
            if (state == SyncState.NotLinked || state == SyncState.NamedViewMissing)
            {
                Dialogs.ShowMessage("There is no Named View to pull from.", "PhysCam");
                return;
            }
            if (state == SyncState.InSync) { Say("already in sync."); return; }
            bool cameraWouldBeLost = state == SyncState.CameraChanged || state == SyncState.LinkUnresolved
                || (state == SyncState.NamedViewChangedExternally && detail != null && detail.StartsWith("Both"));
            if (cameraWouldBeLost && !Confirm((detail ?? "") + "\n\nReplace this camera's position, lens and shift with Named View \"" + r.LinkedViewName + "\"?"))
                return;
            string message;
            if (!NamedViewSync.Pull(_store, r, out message) && message != null) Dialogs.ShowMessage(message, "PhysCam");
            AfterLinkChange(r, message);
        }

        void DoRelink()
        {
            CameraRecord r = Current;
            if (r == null) return;
            string name = PickNamedView("Link \"" + r.Name + "\" to Named View");
            if (name == null) return;
            string message;
            if (!NamedViewSync.Relink(_store, r, name, out message) && message != null) Dialogs.ShowMessage(message, "PhysCam");
            AfterLinkChange(r, message);
        }

        void DoDetach()
        {
            CameraRecord r = Current;
            if (r == null || !r.IsLinked) return;
            string name = r.LinkedViewName;
            NamedViewSync.Detach(r);
            AfterLinkChange(r, "detached from Named View \"" + name + "\" (the Named View was kept).");
        }

        void DoAudit()
        {
            RhinoDoc doc = Doc;
            if (doc == null || _store == null) return;
            foreach (string line in Commands.PhysCamAuditCommand.Audit(_store, doc)) RhinoApp.WriteLine(line);
            UpdateRows();
            UpdateReadouts();
        }

        void DoVRayApply()
        {
            CameraRecord r = Current;
            RhinoDoc doc = Doc;
            if (r == null || doc == null) return;
            if (!RendererAdapters.VRay.IsAvailable)
            {
                Dialogs.ShowMessage(RendererAdapters.VRay.Status, "PhysCam");
                return;
            }
            AdapterResult result = RendererAdapters.VRay.Apply(_store, r, CameraSolver.Solve(r), doc.Views.ActiveView);
            foreach (string m in result.Messages) Say("V-Ray: " + m);
        }

        void DoVRayProbe()
        {
            foreach (string line in RendererAdapters.VRay.Probe().Split('\n')) RhinoApp.WriteLine(line.TrimEnd('\r'));
        }
    }
}
