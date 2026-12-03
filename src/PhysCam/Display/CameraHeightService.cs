using System;
using System.Collections.Generic;
using PhysCam.Model;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rhino.Geometry.Intersect;

namespace PhysCam.Display
{
    /// <summary>Where a camera's eye height is currently measured from.</summary>
    internal struct HeightBase
    {
        /// <summary>Level (along the camera's up axis) of the reference: 0 for the world plane, the hit point for ground.</summary>
        public double Level;
        /// <summary>The reference actually used: Ground only when something was found below the camera.</summary>
        public HeightReference Used;
        /// <summary>The object hit below the camera (Ground), or empty.</summary>
        public Guid GroundObject;
        public Point3d GroundPoint;
    }

    /// <summary>
    /// Eye height in the document: finds the ground below a camera (the first visible surface, polysurface, extrusion,
    /// mesh or SubD straight down along the camera's up axis, block instances included) and applies the height lock.
    /// Results are cached until the camera moves or a non-PhysCam object changes.
    /// </summary>
    internal static class CameraHeightService
    {
        sealed class Cached
        {
            public Point3d Position;
            public Vector3d Up;
            public long Version;
            public bool Hit;
            public double Level;
            public Guid Object;
            public Point3d Point;
        }

        static readonly Dictionary<Guid, Cached> _cache = new Dictionary<Guid, Cached>();
        static long _version;
        static bool _attached;

        public static void Attach()
        {
            if (_attached) return;
            _attached = true;
            EventHandler<RhinoObjectEventArgs> changed = (s, e) => { if (!HelperManager.IsHelper(e.TheObject)) _version++; };
            RhinoDoc.AddRhinoObject += changed;
            RhinoDoc.DeleteRhinoObject += changed;
            RhinoDoc.UndeleteRhinoObject += changed;
            RhinoDoc.ReplaceRhinoObject += (s, e) => { if (!HelperManager.IsHelper(e.NewRhinoObject)) _version++; };
            RhinoDoc.ModifyObjectAttributes += (s, e) => { if (!HelperManager.IsHelper(e.RhinoObject)) _version++; };
            RhinoDoc.LayerTableEvent += (s, e) => _version++;
            RhinoDoc.CloseDocument += (s, e) => { _cache.Clear(); _version++; };
        }

        /// <summary>The reference the record's height is measured from right now.</summary>
        public static HeightBase BaseOf(RhinoDoc doc, CameraRecord r)
        {
            var b = new HeightBase { Level = 0, Used = HeightReference.World };
            if (doc == null || r.HeightReference != HeightReference.Ground) return b;
            double level; Guid id; Point3d point;
            if (GroundBelow(doc, r, out level, out id, out point))
            {
                b.Level = level; b.Used = HeightReference.Ground; b.GroundObject = id; b.GroundPoint = point;
            }
            return b;
        }

        /// <summary>Current eye height and its reference.</summary>
        public static double HeightOf(RhinoDoc doc, CameraRecord r, out HeightBase b)
        {
            b = BaseOf(doc, r);
            return CameraHeight.HeightAbove(r, b.Level);
        }

        /// <summary>Sets the eye height above the current reference (moving camera and target together).</summary>
        public static bool SetHeight(RhinoDoc doc, CameraRecord r, double height)
        {
            HeightBase b = BaseOf(doc, r);
            if (!CameraHeight.SetHeight(r, b.Level, height)) return false;
            if (r.HeightLock) r.LockedHeight = height;
            return true;
        }

        /// <summary>
        /// Keeps a locked camera at its height: called for every committed change, so moving the glyph, editing the
        /// position or navigating a camera view all keep the eye height. With Ground and nothing below, nothing changes.
        /// Returns true when the record was moved.
        /// </summary>
        public static bool ApplyLock(RhinoDoc doc, CameraRecord r)
        {
            if (!r.HeightLock || doc == null) return false;
            if (r.HeightReference == HeightReference.Ground)
            {
                HeightBase b = BaseOf(doc, r);
                if (b.Used != HeightReference.Ground) return false;
                return Move(r, b.Level);
            }
            return Move(r, 0.0);
        }

        static bool Move(CameraRecord r, double level)
        {
            double now = CameraHeight.HeightAbove(r, level);
            double tol = 1e-9 * Math.Max(1.0, Math.Abs(r.LockedHeight));
            if (Math.Abs(now - r.LockedHeight) <= tol) return false;
            return CameraHeight.SetHeight(r, level, r.LockedHeight);
        }

        // ------------------------------------------------------------------ ground probe

        static bool GroundBelow(RhinoDoc doc, CameraRecord r, out double level, out Guid hitObject, out Point3d hitPoint)
        {
            level = 0; hitObject = Guid.Empty; hitPoint = Point3d.Unset;
            Vector3d up = CameraHeight.UpAxis(r);
            Cached c;
            if (_cache.TryGetValue(r.Id, out c) && c.Version == _version && c.Position.DistanceTo(r.Position) < 1e-12 && (c.Up - up).Length < 1e-12)
            {
                level = c.Level; hitObject = c.Object; hitPoint = c.Point;
                return c.Hit;
            }

            var ray = new Ray3d(r.Position, -up);
            var rayUp = new Ray3d(r.Position, up);
            double best = double.PositiveInfinity;
            double insideTop = double.NegativeInfinity;
            var settings = new ObjectEnumeratorSettings
            {
                NormalObjects = true, LockedObjects = true, HiddenObjects = false, ReferenceObjects = true,
                VisibleFilter = true, IncludeLights = false, IncludeGrips = false, DeletedObjects = false,
                ObjectTypeFilter = ObjectType.Brep | ObjectType.Surface | ObjectType.Extrusion | ObjectType.Mesh | ObjectType.SubD | ObjectType.InstanceReference,
            };
            foreach (RhinoObject obj in doc.Objects.GetObjectList(settings))
            {
                if (HelperManager.IsHelper(obj) || !LayerShown(doc, obj)) continue;
                Point3d p;
                // The eye inside a closed solid (moved sideways onto a higher platform or into terrain): the ground is
                // where the solid ends above the eye, so a locked camera steps up onto it.
                if (Contains(doc, obj.Geometry, Transform.Identity, r.Position, 0)
                    && HitObject(doc, obj.Geometry, Transform.Identity, rayUp, 0, out p))
                {
                    double top = CameraHeight.LevelOf(r, p);
                    if (top > insideTop) { insideTop = top; hitObject = obj.Id; hitPoint = p; }
                    continue;
                }
                if (!double.IsNegativeInfinity(insideTop)) continue;
                if (HitObject(doc, obj.Geometry, Transform.Identity, ray, 0, out p))
                {
                    double d = (r.Position - p) * up;
                    if (d > 1e-9 && d < best) { best = d; hitObject = obj.Id; hitPoint = p; }
                }
            }
            if (!double.IsNegativeInfinity(insideTop))
            {
                level = insideTop;
                _cache[r.Id] = new Cached { Position = r.Position, Up = up, Version = _version, Hit = true, Level = level, Object = hitObject, Point = hitPoint };
                return true;
            }
            bool hit = !double.IsInfinity(best);
            if (hit) level = CameraHeight.LevelOf(r, hitPoint);
            _cache[r.Id] = new Cached { Position = r.Position, Up = up, Version = _version, Hit = hit, Level = level, Object = hitObject, Point = hitPoint };
            return hit;
        }

        static bool LayerShown(RhinoDoc doc, RhinoObject obj)
        {
            int i = obj.Attributes.LayerIndex;
            if (i < 0 || i >= doc.Layers.Count) return true;
            Layer layer = doc.Layers[i];
            return layer == null || layer.IsVisible;
        }

        /// <summary>
        /// First hit of the ray with one piece of geometry placed by <paramref name="xform"/> (block instances recurse,
        /// to a depth of 8). The hit point is in world coordinates.
        /// </summary>
        static bool HitObject(RhinoDoc doc, GeometryBase g, Transform xform, Ray3d worldRay, int depth, out Point3d hit)
        {
            hit = Point3d.Unset;
            if (g == null || depth > 8) return false;

            // Quick reject on the bounding box (in world space).
            BoundingBox box = g.GetBoundingBox(xform);
            if (!box.IsValid) return false;
            box.Inflate(Math.Max(box.Diagonal.Length * 1e-6, 1e-9));
            Interval span;
            var line = new Line(worldRay.Position, worldRay.Position + worldRay.Direction * (box.Diagonal.Length + worldRay.Position.DistanceTo(box.Center) * 2 + 1));
            if (!Intersection.LineBox(line, box, 0.0, out span)) return false;

            var instance = g as InstanceReferenceGeometry;
            if (instance != null)
            {
                InstanceDefinition def = doc.InstanceDefinitions.FindId(instance.ParentIdefId);
                if (def == null) return false;
                Transform child = xform * instance.Xform;
                double best = double.PositiveInfinity;
                foreach (RhinoObject sub in def.GetObjects())
                {
                    Point3d p;
                    if (sub == null || HelperManager.IsHelper(sub)) continue;
                    if (HitObject(doc, sub.Geometry, child, worldRay, depth + 1, out p))
                    {
                        double d = (p - worldRay.Position) * worldRay.Direction;
                        if (d >= 0 && d < best) { best = d; hit = p; }
                    }
                }
                return !double.IsInfinity(best);
            }

            // Test in the geometry's own space: transform the ray back, then the hit forward.
            Transform inverse;
            if (!xform.TryGetInverse(out inverse)) return false;
            Point3d o = worldRay.Position; o.Transform(inverse);
            Point3d o2 = worldRay.Position + worldRay.Direction; o2.Transform(inverse);
            Vector3d dir = o2 - o;
            if (!dir.Unitize()) return false;
            var localRay = new Ray3d(o, dir);

            Point3d local;
            if (!HitLocal(g, localRay, out local)) return false;
            local.Transform(xform);
            hit = local;
            return (hit - worldRay.Position) * worldRay.Direction >= 0;
        }

        /// <summary>True when <paramref name="worldPoint"/> is strictly inside a closed solid (block instances recurse).</summary>
        static bool Contains(RhinoDoc doc, GeometryBase g, Transform xform, Point3d worldPoint, int depth)
        {
            if (g == null || depth > 8) return false;
            BoundingBox box = g.GetBoundingBox(xform);
            if (!box.IsValid || !box.Contains(worldPoint)) return false;
            var instance = g as InstanceReferenceGeometry;
            if (instance != null)
            {
                InstanceDefinition def = doc.InstanceDefinitions.FindId(instance.ParentIdefId);
                if (def == null) return false;
                Transform child = xform * instance.Xform;
                foreach (RhinoObject sub in def.GetObjects())
                    if (sub != null && !HelperManager.IsHelper(sub) && Contains(doc, sub.Geometry, child, worldPoint, depth + 1)) return true;
                return false;
            }
            Transform inverse;
            if (!xform.TryGetInverse(out inverse)) return false;
            Point3d local = worldPoint; local.Transform(inverse);
            double tol = doc.ModelAbsoluteTolerance;
            Brep brep = g as Brep;
            var ext = g as Extrusion;
            if (ext != null && ext.IsSolid) brep = ext.ToBrep(true);
            if (brep != null) return brep.IsSolid && brep.IsPointInside(local, tol, true);
            var mesh = g as Mesh;
            if (mesh != null) return mesh.IsClosed && mesh.IsPointInside(local, tol, true);
            return false;
        }

        static bool HitLocal(GeometryBase g, Ray3d ray, out Point3d hit)
        {
            hit = Point3d.Unset;
            Mesh mesh = g as Mesh;
            var subd = g as SubD;
            if (subd != null) mesh = Mesh.CreateFromSubD(subd, 2);
            if (mesh != null)
            {
                double t = Intersection.MeshRay(mesh, ray);
                if (t < 0) return false;
                hit = ray.PointAt(t);
                return true;
            }
            Brep brep = g as Brep;
            if (brep == null)
            {
                var ext = g as Extrusion;
                if (ext != null) brep = ext.ToBrep(true);
                var srf = g as Surface;
                if (srf != null) brep = srf.ToBrep();
            }
            if (brep == null) return false;
            Point3d[] pts = Intersection.RayShoot(ray, new GeometryBase[] { brep }, 1);
            if (pts == null || pts.Length == 0) return false;
            hit = pts[0];
            return true;
        }
    }
}
