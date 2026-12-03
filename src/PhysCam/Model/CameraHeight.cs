using System;
using Rhino.Geometry;

namespace PhysCam.Model
{
    /// <summary>What a camera's eye height is measured from.</summary>
    public enum HeightReference
    {
        /// <summary>The world plane through the origin, perpendicular to the camera's up axis (world XY for the default Z up).</summary>
        World = 0,
        /// <summary>The first visible object straight below the camera (floor, terrain); World when nothing is below.</summary>
        Ground = 1,
    }

    /// <summary>
    /// Eye-height mathematics. Heights are measured along the camera record's up axis (<see cref="CameraRecord.UpVector"/>),
    /// in model units. A "level" is a coordinate along that axis: the world plane is level 0, the ground below the camera
    /// is the level of the hit point. Pure functions, testable outside Rhino.
    /// </summary>
    public static class CameraHeight
    {
        /// <summary>The record's up axis, normalised (world Z when degenerate).</summary>
        public static Vector3d UpAxis(CameraRecord r)
        {
            Vector3d a = r.UpVector;
            double len = Math.Sqrt(a.X * a.X + a.Y * a.Y + a.Z * a.Z);
            if (!(len > 1e-12) || double.IsInfinity(len)) return Vector3d.ZAxis;
            return new Vector3d(a.X / len, a.Y / len, a.Z / len);
        }

        /// <summary>Level of a point along the record's up axis (0 on the world plane through the origin).</summary>
        public static double LevelOf(CameraRecord r, Point3d p)
        {
            Vector3d a = UpAxis(r);
            return p.X * a.X + p.Y * a.Y + p.Z * a.Z;
        }

        /// <summary>Eye height of the camera above <paramref name="groundLevel"/> (a level along the up axis).</summary>
        public static double HeightAbove(CameraRecord r, double groundLevel)
        {
            return LevelOf(r, r.Position) - groundLevel;
        }

        /// <summary>
        /// Moves the camera so its eye height above <paramref name="groundLevel"/> is <paramref name="height"/>. Position
        /// and target move by the same vector along the up axis, so the aim, pitch and framing are unchanged.
        /// Returns false (and changes nothing) for a non-finite height.
        /// </summary>
        public static bool SetHeight(CameraRecord r, double groundLevel, double height)
        {
            if (double.IsNaN(height) || double.IsInfinity(height) || double.IsNaN(groundLevel) || double.IsInfinity(groundLevel)) return false;
            double delta = height - HeightAbove(r, groundLevel);
            if (delta == 0) return true;
            Vector3d move = UpAxis(r) * delta;
            r.Position += move;
            r.Target += move;
            return true;
        }

        /// <summary>
        /// The horizon line in the frame: the image of the plane through the eye perpendicular to the up axis. Returned
        /// as two points in normalised frame coordinates (u, v in [0, 1], origin bottom-left) where the line crosses the
        /// frame border. False when the horizon is not inside the frame (or the camera looks straight up or down).
        /// </summary>
        public static bool HorizonInFrame(SolvedCamera s, out double u0, out double v0, out double u1, out double v1)
        {
            u0 = v0 = u1 = v1 = 0;
            Vector3d a = s.UpAxis;
            // Direction (F + R x + U y) is horizontal when  fa + x ra + y ua = 0  (x, y are frame tangents).
            double fa = s.Forward * a, ra = s.Right * a, ua = s.Up * a;
            double l = s.TanLeft, rt = s.TanRight, b = s.TanBottom, t = s.TanTop;
            if (!(rt > l) || !(t > b)) return false;

            // Intersect the line with the four frame edges, keep the points on the border.
            var hits = new System.Collections.Generic.List<Point2d>();
            Action<double, double> add = (x, y) =>
            {
                if (x < l - 1e-12 || x > rt + 1e-12 || y < b - 1e-12 || y > t + 1e-12) return;
                foreach (Point2d h in hits) if (Math.Abs(h.X - x) < 1e-12 && Math.Abs(h.Y - y) < 1e-12) return;
                hits.Add(new Point2d(x, y));
            };
            if (Math.Abs(ua) > 1e-15)
            {
                add(l, -(fa + ra * l) / ua);
                add(rt, -(fa + ra * rt) / ua);
            }
            if (Math.Abs(ra) > 1e-15)
            {
                add(-(fa + ua * b) / ra, b);
                add(-(fa + ua * t) / ra, t);
            }
            if (hits.Count < 2) return false;
            Point2d p = hits[0], q = hits[1];
            if (Math.Abs(p.X - q.X) < 1e-12 && Math.Abs(p.Y - q.Y) < 1e-12) return false;
            if (p.X > q.X) { Point2d tmp = p; p = q; q = tmp; }
            u0 = (p.X - l) / (rt - l); v0 = (p.Y - b) / (t - b);
            u1 = (q.X - l) / (rt - l); v1 = (q.Y - b) / (t - b);
            return true;
        }
    }
}
