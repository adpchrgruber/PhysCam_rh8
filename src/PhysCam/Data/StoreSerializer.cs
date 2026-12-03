using System;
using System.Collections.Generic;
using PhysCam.Model;
using Rhino;
using Rhino.Collections;
using Rhino.FileIO;
using Rhino.Geometry;

namespace PhysCam.Data
{
    /// <summary>
    /// Versioned persistence of the camera table.
    ///
    /// Layout in the 3dm plug-in chunk:
    ///   3dm chunk version (ChunkMajor.ChunkMinor)  - container version; a different major is not readable.
    ///   ArchivableDictionary                        - "SchemaVersion" (int) + settings + "CameraCount" + "Camera0..n" (dictionaries).
    ///   Optional "ModelUnitSystem" (int, Rhino.UnitSystem of the writing document) lets import / paste scale camera
    ///   coordinates into the receiving document's units. Files without it are merged unscaled.
    ///
    /// Schema rules
    ///   * Adding optional keys does not need a schema bump: missing keys fall back to defaults, unknown keys are ignored.
    ///   * Changing the meaning of an existing key needs a SchemaVersion bump and a step in <see cref="Migrate"/>.
    /// </summary>
    public static class StoreSerializer
    {
        public const int ChunkMajor = 1;
        public const int ChunkMinor = 0;
        public const int CurrentSchemaVersion = 1;

        public static void Write(CameraStore store, BinaryArchiveWriter archive)
        {
            archive.Write3dmChunkVersion(ChunkMajor, ChunkMinor);
            archive.WriteDictionary(ToDictionary(store));
        }

        /// <summary>
        /// Reads the archive into <paramref name="store"/>, replacing its cameras and settings. Callers that merge
        /// (import / paste) read into a scratch store and then use <see cref="MergeImported"/>.
        /// <paramref name="sourceUnits"/> is the model unit system of the writing document, or
        /// <see cref="UnitSystem.Unset"/> when the file does not say.
        /// </summary>
        public static bool Read(CameraStore store, BinaryArchiveReader archive, out UnitSystem sourceUnits, out string message)
        {
            message = null;
            sourceUnits = UnitSystem.Unset;
            int major, minor;
            archive.Read3dmChunkVersion(out major, out minor);
            if (major != ChunkMajor)
            {
                message = "PhysCam data in this file uses container version " + major + "." + minor
                    + ", which this version of PhysCam cannot read. The cameras were not loaded.";
                return false;
            }
            ArchivableDictionary dict = archive.ReadDictionary();
            if (dict == null)
            {
                message = "PhysCam data in this file could not be read.";
                return false;
            }
            sourceUnits = (UnitSystem)dict.GetInteger("ModelUnitSystem", (int)UnitSystem.Unset);
            return FromDictionary(store, dict, false, out message);
        }

        /// <summary>
        /// Merges cameras read from an imported / pasted file into <paramref name="host"/> and returns the records added.
        /// Records whose Id already exists are skipped (re-import of the same data). Coordinates are multiplied by
        /// <paramref name="unitScale"/>. A Named View link is kept only when <paramref name="doc"/> has a Named View with
        /// the linked id that no other camera links; otherwise the id and sync snapshots are cleared, and the name is
        /// dropped too when the host has an unrelated Named View of that name (so it can never bind by name).
        /// Ids (camera and helper object ids) are kept so helper objects imported with the file can be matched.
        /// </summary>
        public static List<CameraRecord> MergeImported(CameraStore host, CameraStore incoming, double unitScale, RhinoDoc doc)
        {
            var added = new List<CameraRecord>();
            if (!(unitScale > 0) || double.IsInfinity(unitScale)) unitScale = 1.0;
            foreach (CameraRecord rec in incoming.Cameras)
            {
                if (host.Find(rec.Id) != null) continue;
                if (unitScale != 1.0) Scale(rec, unitScale);

                bool keepLink = false;
                if (rec.LinkedViewId != Guid.Empty && doc != null)
                {
                    for (int i = 0; i < doc.NamedViews.Count && !keepLink; i++)
                        keepLink = doc.NamedViews[i].NamedViewId == rec.LinkedViewId;
                    if (keepLink)
                        foreach (CameraRecord c in host.Cameras)
                            if (c.LinkedViewId == rec.LinkedViewId) { keepLink = false; break; }
                }
                if (!keepLink)
                {
                    rec.LinkedViewId = Guid.Empty;
                    rec.SyncedCameraPose = default(FramePose);
                    rec.SyncedViewPose = default(FramePose);
                    if (!string.IsNullOrEmpty(rec.LinkedViewName) && (doc == null || doc.NamedViews.FindByName(rec.LinkedViewName) >= 0))
                        rec.LinkedViewName = null;
                }

                rec.Name = host.UniqueName(rec.Name);
                host.Cameras.Add(rec);
                added.Add(rec);
            }
            return added;
        }

        /// <summary>Scales every length of a record (station, clipping, sync snapshot locations) by <paramref name="s"/>.</summary>
        static void Scale(CameraRecord r, double s)
        {
            r.Position = new Point3d(r.Position.X * s, r.Position.Y * s, r.Position.Z * s);
            r.Target = new Point3d(r.Target.X * s, r.Target.Y * s, r.Target.Z * s);
            r.NearClip *= s;
            r.OrthoWidth *= s;
            r.LockedHeight *= s;
            r.FarClip *= s;
            if (r.SyncedCameraPose.IsValid) r.SyncedCameraPose.Location = new Point3d(r.SyncedCameraPose.Location.X * s, r.SyncedCameraPose.Location.Y * s, r.SyncedCameraPose.Location.Z * s);
            if (r.SyncedViewPose.IsValid) r.SyncedViewPose.Location = new Point3d(r.SyncedViewPose.Location.X * s, r.SyncedViewPose.Location.Y * s, r.SyncedViewPose.Location.Z * s);
            ScaleParallelEdges(ref r.SyncedCameraPose, s);
            ScaleParallelEdges(ref r.SyncedViewPose, s);
        }

        /// <summary>A parallel pose's frame edges are lengths (a perspective pose's are unitless tangents).</summary>
        static void ScaleParallelEdges(ref FramePose p, double s)
        {
            if (!p.IsValid || !p.Parallel) return;
            p.Left *= s; p.Right *= s; p.Bottom *= s; p.Top *= s;
        }

        public static ArchivableDictionary ToDictionary(CameraStore store)
        {
            var d = new ArchivableDictionary(CurrentSchemaVersion, "PhysCam");
            d.Set("SchemaVersion", CurrentSchemaVersion);
            RhinoDoc doc = store.Document;
            if (doc != null) d.Set("ModelUnitSystem", (int)doc.ModelUnitSystem);
            d.Set("GlyphSize", store.GlyphSize);
            d.Set("ShowSafeFrame", store.ShowSafeFrame);
            d.Set("ShowFrustums", store.ShowFrustums);
            d.Set("ShowClippingPlanes", store.ShowClippingPlanes);    // optional key (added without schema bump)
            d.Set("NavigationEditsCamera", store.NavigationEditsCamera);
            d.Set("ApplyOutputToRenderSettings", store.ApplyOutputToRenderSettings);
            d.Set("Guides", (int)store.Guides);                        // optional key (0.10)
            d.Set("CameraCount", store.Cameras.Count);
            for (int i = 0; i < store.Cameras.Count; i++)
                d.Set("Camera" + i, CameraToDictionary(store.Cameras[i]));
            return d;
        }

        public static bool FromDictionary(CameraStore store, ArchivableDictionary d, bool merge, out string message)
        {
            message = null;
            int schema = d.GetInteger("SchemaVersion", 0);
            if (schema > CurrentSchemaVersion)
            {
                message = "This file was saved by a newer PhysCam (schema " + schema + "). Cameras were loaded, but newer settings may be ignored.";
            }
            d = Migrate(d, schema);

            if (!merge)
            {
                store.Cameras.Clear();
                store.GlyphSize = d.GetDouble("GlyphSize", 0.0);
                store.ShowSafeFrame = d.GetBool("ShowSafeFrame", true);
                store.ShowFrustums = d.GetBool("ShowFrustums", true);
                store.ShowClippingPlanes = d.GetBool("ShowClippingPlanes", false);
                store.NavigationEditsCamera = d.GetBool("NavigationEditsCamera", false);
                store.ApplyOutputToRenderSettings = d.GetBool("ApplyOutputToRenderSettings", true);
                store.Guides = (GuideSet)(d.GetInteger("Guides", 0) & 7);
            }

            int count = d.GetInteger("CameraCount", 0);
            for (int i = 0; i < count; i++)
            {
                object o;
                if (!d.TryGetValue("Camera" + i, out o)) continue;
                var cd = o as ArchivableDictionary;
                if (cd == null) continue;
                CameraRecord rec = CameraFromDictionary(cd);
                if (rec == null) continue;
                if (store.Find(rec.Id) != null) continue;          // already present (re-import of the same file)
                if (merge) rec.Name = store.UniqueName(rec.Name);
                store.Cameras.Add(rec);
            }
            return true;
        }

        /// <summary>Upgrades older dictionaries step by step. Schema 1 is the first public schema, so nothing to do yet.</summary>
        static ArchivableDictionary Migrate(ArchivableDictionary d, int fromSchema)
        {
            // Example for the future:
            // if (fromSchema < 2) { ...rename / convert keys...; }
            return d;
        }

        static ArchivableDictionary CameraToDictionary(CameraRecord r)
        {
            var d = new ArchivableDictionary();
            d.Set("Id", r.Id);
            d.Set("Name", r.Name ?? "");
            d.Set("Position", r.Position);
            d.Set("Target", r.Target);
            d.Set("UpVector", r.UpVector);
            d.Set("RollDegrees", r.RollDegrees);
            d.Set("FocalLength", r.FocalLength);
            d.Set("SensorPreset", (int)r.SensorPreset);
            d.Set("SensorWidth", r.SensorWidth);
            d.Set("SensorHeight", r.SensorHeight);
            d.Set("GateFit", (int)r.GateFit);
            d.Set("ShiftHPercent", r.ShiftHPercent);
            d.Set("ShiftVPercent", r.ShiftVPercent);
            d.Set("AutoVertical", r.AutoVertical);                   // kept for files read by 0.9
            d.Set("Projection", (int)r.Projection);                  // optional keys (0.10)
            d.Set("OrthoWidth", r.OrthoWidth);
            d.Set("ObliqueAngle", r.ObliqueAngle);
            d.Set("ObliqueDepth", r.ObliqueDepth);
            d.Set("HeightReference", (int)r.HeightReference);
            d.Set("HeightLock", r.HeightLock);
            d.Set("LockedHeight", r.LockedHeight);
            d.Set("OutputWidth", r.OutputWidth);
            d.Set("OutputHeight", r.OutputHeight);
            d.Set("LockAspect", r.LockAspect);
            d.Set("AutoClip", r.AutoClip);
            d.Set("NearClip", r.NearClip);
            d.Set("FarClip", r.FarClip);
            d.Set("HelpersVisible", r.HelpersVisible);
            d.Set("GlyphObjectId", r.GlyphObjectId);
            d.Set("TargetObjectId", r.TargetObjectId);
            d.Set("LinkedViewName", r.LinkedViewName ?? "");
            d.Set("LinkedViewId", r.LinkedViewId);
            if (r.SyncedCameraPose.IsValid) d.Set("SyncedCameraPose", PoseToDictionary(r.SyncedCameraPose));
            if (r.SyncedViewPose.IsValid) d.Set("SyncedViewPose", PoseToDictionary(r.SyncedViewPose));

            var v = new ArchivableDictionary();
            v.Set("Enabled", r.VRay.Enabled);
            v.Set("FNumber", r.VRay.FNumber);
            v.Set("ShutterSpeed", r.VRay.ShutterSpeed);
            v.Set("Iso", r.VRay.Iso);
            v.Set("DepthOfField", r.VRay.DepthOfField);
            v.Set("FocusOnTarget", r.VRay.FocusOnTarget);
            v.Set("ApplyOnActivate", r.VRay.ApplyOnActivate);
            d.Set("VRay", v);
            return d;
        }

        static CameraRecord CameraFromDictionary(ArchivableDictionary d)
        {
            var r = new CameraRecord();
            Guid id = d.GetGuid("Id", Guid.Empty);
            if (id == Guid.Empty) return null;
            r.Id = id;
            r.Name = d.GetString("Name", "PhysCam");
            r.Position = d.GetPoint3d("Position", r.Position);
            r.Target = d.GetPoint3d("Target", r.Target);
            r.UpVector = d.GetVector3d("UpVector", Vector3d.ZAxis);
            r.RollDegrees = d.GetDouble("RollDegrees", 0);
            r.FocalLength = d.GetDouble("FocalLength", 35);
            r.SensorPreset = (SensorPreset)d.GetInteger("SensorPreset", 0);
            r.SensorWidth = d.GetDouble("SensorWidth", 36);
            r.SensorHeight = d.GetDouble("SensorHeight", 24);
            r.GateFit = (GateFit)d.GetInteger("GateFit", 0);
            r.ShiftHPercent = d.GetDouble("ShiftHPercent", 0);
            r.ShiftVPercent = d.GetDouble("ShiftVPercent", 0);
            r.AutoVertical = d.GetBool("AutoVertical", false);
            // Projection wins when present; 0.9 files only have AutoVertical (two-point perspective).
            r.Projection = (ProjectionMode)d.GetInteger("Projection", (int)r.Projection);
            r.OrthoWidth = d.GetDouble("OrthoWidth", r.OrthoWidth);
            r.ObliqueAngle = d.GetDouble("ObliqueAngle", r.ObliqueAngle);
            r.ObliqueDepth = d.GetDouble("ObliqueDepth", r.ObliqueDepth);
            r.HeightReference = (HeightReference)d.GetInteger("HeightReference", 0);
            r.HeightLock = d.GetBool("HeightLock", false);
            r.LockedHeight = d.GetDouble("LockedHeight", r.LockedHeight);
            r.OutputWidth = d.GetInteger("OutputWidth", 1920);
            r.OutputHeight = d.GetInteger("OutputHeight", 1080);
            r.LockAspect = d.GetBool("LockAspect", true);
            r.AutoClip = d.GetBool("AutoClip", true);
            r.NearClip = d.GetDouble("NearClip", 0.1);
            r.FarClip = d.GetDouble("FarClip", 10000);
            r.HelpersVisible = d.GetBool("HelpersVisible", true);
            r.GlyphObjectId = d.GetGuid("GlyphObjectId", Guid.Empty);
            r.TargetObjectId = d.GetGuid("TargetObjectId", Guid.Empty);
            string link = d.GetString("LinkedViewName", "");
            r.LinkedViewName = string.IsNullOrEmpty(link) ? null : link;
            r.LinkedViewId = d.GetGuid("LinkedViewId", Guid.Empty);
            r.SyncedCameraPose = PoseFromDictionary(d, "SyncedCameraPose");
            r.SyncedViewPose = PoseFromDictionary(d, "SyncedViewPose");

            object o;
            if (d.TryGetValue("VRay", out o) && o is ArchivableDictionary)
            {
                var v = (ArchivableDictionary)o;
                r.VRay.Enabled = v.GetBool("Enabled", false);
                r.VRay.FNumber = v.GetDouble("FNumber", 8);
                r.VRay.ShutterSpeed = v.GetDouble("ShutterSpeed", 200);
                r.VRay.Iso = v.GetDouble("Iso", 100);
                r.VRay.DepthOfField = v.GetBool("DepthOfField", false);
                r.VRay.FocusOnTarget = v.GetBool("FocusOnTarget", true);
                r.VRay.ApplyOnActivate = v.GetBool("ApplyOnActivate", false);
            }
            r.Sanitize();
            return r;
        }

        static ArchivableDictionary PoseToDictionary(FramePose p)
        {
            var d = new ArchivableDictionary();
            d.Set("Location", p.Location);
            d.Set("Direction", p.Direction);
            d.Set("Up", p.Up);
            d.Set("Left", p.Left);
            d.Set("Right", p.Right);
            d.Set("Bottom", p.Bottom);
            d.Set("Top", p.Top);
            if (p.Parallel) d.Set("Parallel", true);   // optional key (0.10)
            return d;
        }

        static FramePose PoseFromDictionary(ArchivableDictionary parent, string key)
        {
            object o;
            if (!parent.TryGetValue(key, out o) || !(o is ArchivableDictionary)) return default(FramePose);
            var d = (ArchivableDictionary)o;
            return new FramePose
            {
                IsValid = true,
                Location = d.GetPoint3d("Location", Point3d.Origin),
                Direction = d.GetVector3d("Direction", Vector3d.YAxis),
                Up = d.GetVector3d("Up", Vector3d.ZAxis),
                Left = d.GetDouble("Left", -0.5),
                Right = d.GetDouble("Right", 0.5),
                Bottom = d.GetDouble("Bottom", -0.5),
                Top = d.GetDouble("Top", 0.5),
                Parallel = d.GetBool("Parallel", false),
            };
        }
    }
}
