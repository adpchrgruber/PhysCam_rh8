using System.Collections.Generic;
using System.Drawing;
using PhysCam.Data;
using PhysCam.Model;
using PhysCam.Views;
using Rhino;
using Rhino.Display;

namespace PhysCam.Rendering
{
    public sealed class AdapterResult
    {
        public bool Success = true;
        public readonly List<string> Messages = new List<string>();

        public AdapterResult Fail(string message) { Success = false; Messages.Add(message); return this; }
        public AdapterResult Note(string message) { Messages.Add(message); return this; }
    }

    /// <summary>
    /// Translates a solved PhysCam into the camera of one renderer / display target.
    /// Adapters must be safe to construct and query when their renderer is not installed.
    /// </summary>
    public interface ICameraRendererAdapter
    {
        string Name { get; }
        /// <summary>True when the target renderer is present in this Rhino session.</summary>
        bool IsAvailable { get; }
        /// <summary>One-line, user-facing description of availability and support level.</summary>
        string Status { get; }
        /// <summary>Whether this adapter should run automatically when the camera is activated.</summary>
        bool AppliesOnActivate(CameraRecord record);
        AdapterResult Apply(CameraStore store, CameraRecord record, SolvedCamera solved, RhinoView view);
    }

    public static class RendererAdapters
    {
        public static readonly RhinoViewportAdapter Rhino = new RhinoViewportAdapter();
        public static readonly VrayAdapter VRay = new VrayAdapter();
        public static readonly ICameraRendererAdapter[] All = { Rhino, VRay };
    }

    /// <summary>
    /// The baseline adapter: sets the Rhino viewport projection (asymmetric frustum for lens shift) and, optionally,
    /// the document render resolution. Every renderer that renders "the active Rhino viewport" inherits position,
    /// direction and field of view from this.
    /// </summary>
    public sealed class RhinoViewportAdapter : ICameraRendererAdapter
    {
        public string Name { get { return "Rhino viewport"; } }
        public bool IsAvailable { get { return true; } }
        public string Status { get { return "Viewport projection, lens shift (asymmetric frustum) and render resolution."; } }
        public bool AppliesOnActivate(CameraRecord record) { return true; }

        public AdapterResult Apply(CameraStore store, CameraRecord record, SolvedCamera solved, RhinoView view)
        {
            var result = new AdapterResult();
            RhinoDoc doc = store.Document;
            if (doc == null || view == null) return result.Fail("No active view.");

            var page = view as RhinoPageView;
            if (page != null)
            {
                // A layout: the camera goes into a perspective or parallel detail, never onto the page itself.
                string message;
                if (!ViewportService.LookThroughDetail(store, page, ViewportService.TargetDetail(page), record, out message))
                    return result.Fail(message);
            }
            else if (!ViewportService.LookThrough(store, view, record))
                return result.Fail("Rhino did not accept the camera projection for this view.");

            if (store.ApplyOutputToRenderSettings)
            {
                var size = new Size(record.OutputWidth, record.OutputHeight);
                Rhino.Render.RenderSettings rs = doc.RenderSettings;
                if (rs.UseViewportSize || rs.ImageSize != size)
                {
                    rs.UseViewportSize = false;
                    rs.ImageSize = size;
                    doc.RenderSettings = rs;
                }
            }
            return result;
        }
    }
}
