using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using PhysCam.Model;
using PhysCam.Views;
using Rhino;
using Rhino.Display;
using Rhino.DocObjects;
using Rhino.Geometry;
using EtoBitmap = Eto.Drawing.Bitmap;
using EtoColor = Eto.Drawing.Color;

namespace PhysCam.Display
{
    /// <summary>
    /// Image exports of a camera: the overlay (composition guides, frame border, info band) as a transparent PNG to lay
    /// over a render of the same size, and an equirectangular 360 x 180 degree panorama stitched from six viewport
    /// captures. Drawing uses Eto so it behaves the same on Mac and Windows.
    /// </summary>
    internal static class ImageExports
    {
        // ------------------------------------------------------------------ overlay

        /// <summary>The one-line description of a camera used in the camera view label and the overlay's info band.</summary>
        public static string InfoText(RhinoDoc doc, CameraRecord r, SolvedCamera s)
        {
            string lens;
            switch (r.Projection)
            {
                case ProjectionMode.Orthographic: lens = "orthographic " + r.OrthoWidth.ToString("0.###") + " wide"; break;
                case ProjectionMode.Oblique: lens = "oblique " + r.ObliqueAngle.ToString("0.#") + "° x " + r.ObliqueDepth.ToString("0.##"); break;
                case ProjectionMode.Equirectangular: lens = "360° equirectangular"; break;
                default: lens = r.FocalLength.ToString("0.#") + " mm" + (s.AutoVerticalApplied ? ", two-point" : ""); break;
            }
            HeightBase b;
            double h = CameraHeightService.HeightOf(doc, r, out b);
            string unit = doc == null ? "" : " " + UnitAbbreviation(doc.ModelUnitSystem);
            string height = "eye " + h.ToString("0.##") + unit + (b.Used == HeightReference.Ground ? " above ground" : " above world") + (r.HeightLock ? " (locked)" : "");
            return r.Name + "   " + lens + "   " + r.OutputWidth + " x " + r.OutputHeight + "   " + height;
        }

        static string UnitAbbreviation(UnitSystem u)
        {
            switch (u)
            {
                case UnitSystem.Millimeters: return "mm";
                case UnitSystem.Centimeters: return "cm";
                case UnitSystem.Meters: return "m";
                case UnitSystem.Kilometers: return "km";
                case UnitSystem.Inches: return "in";
                case UnitSystem.Feet: return "ft";
                default: return "";
            }
        }

        /// <summary>
        /// Writes the overlay as a transparent PNG of the camera's output size. Same guides as the camera view (they are
        /// computed in frame coordinates); optional thin frame border and an info band along the bottom edge.
        /// </summary>
        public static void WriteOverlay(RhinoDoc doc, CameraRecord r, GuideSet guides, bool border, bool info, string path)
        {
            SolvedCamera s = CameraSolver.Solve(r);
            int w = r.OutputWidth, h = r.OutputHeight;
            using (var bmp = new EtoBitmap(w, h, Eto.Drawing.PixelFormat.Format32bppRgba))
            {
                using (var g = new Eto.Drawing.Graphics(bmp))
                {
                    g.AntiAlias = true;
                    g.Clear(EtoColor.FromArgb(0, 0, 0, 0));
                    float line = Math.Max(1f, Math.Min(w, h) / 600f);
                    foreach (GuideSegment seg in CompositionGuides.Segments(s, guides, r.OutputAspect))
                    {
                        EtoColor c = GuideColor(seg.Kind);
                        var pen = new Eto.Drawing.Pen(c, seg.Kind == GuideSet.Horizon ? line * 1.5f : line);
                        g.DrawLine(pen, (float)(seg.U0 * w), (float)((1 - seg.V0) * h), (float)(seg.U1 * w), (float)((1 - seg.V1) * h));
                    }
                    if (border)
                        g.DrawRectangle(new Eto.Drawing.Pen(EtoColor.FromArgb(255, 200, 40, 255), line * 2), line, line, w - 2 * line, h - 2 * line);
                    if (info)
                    {
                        float size = Math.Max(10f, h / 48f);
                        var font = new Eto.Drawing.Font(Eto.Drawing.SystemFont.Default, size);
                        string text = InfoText(doc, r, s);
                        float band = size * 2.0f;
                        g.FillRectangle(EtoColor.FromArgb(0, 0, 0, 150), 0, h - band, w, band);
                        g.DrawText(font, EtoColor.FromArgb(255, 255, 255, 255), size * 0.8f, h - band + size * 0.45f, text);
                    }
                }
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
                bmp.Save(path, Eto.Drawing.ImageFormat.Png);
            }
        }

        /// <summary>Guide colours shared by the camera view and the overlay PNG (ARGB).</summary>
        public static EtoColor GuideColor(GuideSet kind)
        {
            switch (kind)
            {
                case GuideSet.Horizon: return EtoColor.FromArgb(40, 200, 230, 230);
                case GuideSet.Centre: return EtoColor.FromArgb(255, 255, 255, 230);
                default: return EtoColor.FromArgb(255, 255, 255, 150);
            }
        }

        // ------------------------------------------------------------------ 360 panorama

        /// <summary>
        /// Captures six 90-degree cube faces from the camera's eye point in <paramref name="view"/>'s display mode and
        /// writes a level equirectangular panorama (<paramref name="width"/> x width/2). The image centre looks along
        /// the camera's heading; pitch and roll are ignored, so the horizon is the middle row. The view is borrowed and
        /// restored afterwards.
        /// </summary>
        public static bool WritePanorama(RhinoDoc doc, RhinoView view, CameraRecord r, int width, string path, out string message)
        {
            message = null;
            if (view == null || view is RhinoPageView) { message = "Use a model viewport (not a layout) for the 360 capture."; return false; }
            width = Math.Max(256, Math.Min(16384, width - width % 2));
            int faceSize = Math.Max(128, width / 4);

            // Level heading frame.
            Vector3d up = CameraHeight.UpAxis(r);
            Vector3d fwd = r.Target - r.Position;
            fwd -= up * (fwd * up);
            if (!fwd.Unitize())
            {
                SolvedCamera s0 = CameraSolver.Solve(r);
                fwd = s0.Up - up * (s0.Up * up);
                if (!fwd.Unitize()) fwd = Vector3d.YAxis;
            }
            Vector3d right = Vector3d.CrossProduct(fwd, up);
            right.Unitize();

            // Faces: direction and image-up vector.
            var dirs = new[] { fwd, right, -fwd, -right, up, -up };
            var ups = new[] { up, up, up, up, -fwd, fwd };
            var faces = new FaceImage[6];

            RhinoViewport vp = view.ActiveViewport;
            var saved = new ViewportInfo(vp);
            ViewportService.Suspend(true);
            PhysCamConduit.SuppressOverlays = true;
            try
            {
                for (int i = 0; i < 6; i++)
                {
                    var vi = new ViewportInfo();
                    vi.ChangeToPerspectiveProjection(1.0, true, 50.0);
                    vi.SetCameraLocation(r.Position);
                    vi.SetCameraDirection(dirs[i]);
                    vi.SetCameraUp(ups[i]);
                    double n = 0.01 * Math.Max(1.0, r.TargetDistance * 0.01);
                    vi.UnlockFrustumSymmetry();
                    vi.SetFrustum(-n, n, -n, n, n, n * 1e7);
                    vi.ScreenPort = new System.Drawing.Rectangle(0, 0, faceSize, faceSize);
                    vp.SetViewProjection(vi, false);
                    var capture = new ViewCapture
                    {
                        Width = faceSize, Height = faceSize, ScaleScreenItems = false,
                        DrawAxes = false, DrawGrid = false, DrawGridAxes = false, TransparentBackground = false,
                    };
                    using (System.Drawing.Bitmap bmp = capture.CaptureToBitmap(view))
                    {
                        if (bmp == null) { message = "Rhino could not capture the view."; return false; }
                        faces[i] = FaceImage.From(bmp);
                    }
                    if (faces[i] == null) { message = "Could not read a captured face."; return false; }
                }
            }
            finally
            {
                vp.SetViewProjection(saved, false);
                PhysCamConduit.SuppressOverlays = false;
                ViewportService.Suspend(false);
                view.Redraw();
            }

            int height = width / 2;
            var pixels = new int[width * height];
            for (int y = 0; y < height; y++)
            {
                double lat = Math.PI / 2 - (y + 0.5) / height * Math.PI;
                double cl = Math.Cos(lat), sl = Math.Sin(lat);
                for (int x = 0; x < width; x++)
                {
                    double lon = (x + 0.5) / width * 2 * Math.PI - Math.PI;
                    Vector3d d = (fwd * Math.Cos(lon) + right * Math.Sin(lon)) * cl + up * sl;
                    int best = 0; double bestDot = double.NegativeInfinity;
                    for (int f = 0; f < 6; f++)
                    {
                        double dot = d * dirs[f];
                        if (dot > bestDot) { bestDot = dot; best = f; }
                    }
                    Vector3d fr = Vector3d.CrossProduct(dirs[best], ups[best]);
                    double tx = (d * fr) / bestDot, ty = (d * ups[best]) / bestDot;
                    double px = (tx + 1) / 2 * faceSize - 0.5, py = (1 - ty) / 2 * faceSize - 0.5;
                    pixels[y * width + x] = faces[best].Sample(px, py);
                }
            }
            using (var outBmp = new EtoBitmap(width, height, Eto.Drawing.PixelFormat.Format32bppRgb))
            {
                using (Eto.Drawing.BitmapData data = outBmp.Lock())
                {
                    var row = new int[width];
                    for (int y = 0; y < height; y++)
                    {
                        for (int x = 0; x < width; x++) row[x] = data.TranslateArgbToData(pixels[y * width + x]);
                        Marshal.Copy(row, 0, data.Data + y * data.ScanWidth, width);
                    }
                }
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
                outBmp.Save(path, Eto.Drawing.ImageFormat.Png);
            }
            return true;
        }

        /// <summary>A captured cube face as ARGB pixels, read through Eto (works on Mac and Windows).</summary>
        sealed class FaceImage
        {
            int _w, _h;
            int[] _argb;

            public static FaceImage From(System.Drawing.Bitmap bmp)
            {
                using (var ms = new MemoryStream())
                {
                    bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                    ms.Position = 0;
                    using (var eto = new EtoBitmap(ms))
                    using (Eto.Drawing.BitmapData data = eto.Lock())
                    {
                        if (data.BytesPerPixel != 4) return null;
                        var img = new FaceImage { _w = eto.Width, _h = eto.Height, _argb = new int[eto.Width * eto.Height] };
                        var row = new int[eto.Width];
                        for (int y = 0; y < eto.Height; y++)
                        {
                            Marshal.Copy(data.Data + y * data.ScanWidth, row, 0, eto.Width);
                            for (int x = 0; x < eto.Width; x++) img._argb[y * eto.Width + x] = data.TranslateDataToArgb(row[x]) | unchecked((int)0xFF000000);
                        }
                        return img;
                    }
                }
            }

            /// <summary>Bilinear sample at pixel coordinates (clamped to the face).</summary>
            public int Sample(double x, double y)
            {
                x = Math.Max(0, Math.Min(_w - 1, x));
                y = Math.Max(0, Math.Min(_h - 1, y));
                int x0 = (int)x, y0 = (int)y, x1 = Math.Min(x0 + 1, _w - 1), y1 = Math.Min(y0 + 1, _h - 1);
                double fx = x - x0, fy = y - y0;
                int c00 = _argb[y0 * _w + x0], c10 = _argb[y0 * _w + x1], c01 = _argb[y1 * _w + x0], c11 = _argb[y1 * _w + x1];
                int result = unchecked((int)0xFF000000);
                for (int shift = 0; shift <= 16; shift += 8)
                {
                    double a = ((c00 >> shift) & 255) * (1 - fx) + ((c10 >> shift) & 255) * fx;
                    double b = ((c01 >> shift) & 255) * (1 - fx) + ((c11 >> shift) & 255) * fx;
                    int v = (int)Math.Round(a * (1 - fy) + b * fy);
                    result |= Math.Max(0, Math.Min(255, v)) << shift;
                }
                return result;
            }
        }
    }
}
