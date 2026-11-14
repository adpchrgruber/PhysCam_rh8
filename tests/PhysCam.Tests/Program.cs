using System;
using PhysCam.Model;
using Rhino.Geometry;

static class Program
{
    static int _failed, _passed;

    static void Check(string name, bool ok, string info = "")
    {
        if (ok) _passed++; else { _failed++; Console.WriteLine("FAIL  " + name + "  " + info); }
    }

    static void Near(string name, double actual, double expected, double tol = 1e-9)
    {
        Check(name, Math.Abs(actual - expected) <= tol, "actual " + actual.ToString("R") + " expected " + expected.ToString("R"));
    }

    /// <summary>Projects a world point into normalised frame coordinates (0..1, origin bottom-left) of a solved camera.</summary>
    static void Project(SolvedCamera s, Point3d p, out double u, out double v)
    {
        Vector3d d = p - s.Location;
        double z = d * s.Forward;
        double tx = (d * s.Right) / z, ty = (d * s.Up) / z;
        u = (tx - s.TanLeft) / (s.TanRight - s.TanLeft);
        v = (ty - s.TanBottom) / (s.TanTop - s.TanBottom);
    }

    static int Main()
    {
        // --- field of view from focal length and sensor
        var r = new CameraRecord { FocalLength = 36, OutputWidth = 3000, OutputHeight = 2000 };
        SolvedCamera s = CameraSolver.Solve(r);
        Near("36mm on 36mm sensor -> hfov", s.HorizontalFovDegrees, 2 * Math.Atan(0.5) * 180 / Math.PI, 1e-12);
        Near("3:2 output -> gate height 24", s.GateHeight, 24, 1e-12);
        Near("vfov", s.VerticalFovDegrees, 2 * Math.Atan(12.0 / 36.0) * 180 / Math.PI, 1e-12);
        Near("focal from fov round trip", CameraSolver.FocalFromFov(36, s.HorizontalFovDegrees), 36, 1e-9);

        // --- gate fit
        double gw, gh;
        CameraSolver.EffectiveGate(36, 24, 16.0 / 9, GateFit.Horizontal, out gw, out gh);
        Near("fit width 16:9", gh, 20.25, 1e-12);
        CameraSolver.EffectiveGate(36, 24, 1.0, GateFit.Vertical, out gw, out gh);
        Near("fit height 1:1", gw, 24, 1e-12);
        CameraSolver.EffectiveGate(36, 24, 1.0, GateFit.Crop, out gw, out gh);
        Check("crop 1:1 stays inside sensor", Math.Abs(gw - 24) < 1e-12 && Math.Abs(gh - 24) < 1e-12);
        CameraSolver.EffectiveGate(36, 24, 2.0, GateFit.Crop, out gw, out gh);
        Check("crop 2:1 stays inside sensor", Math.Abs(gw - 36) < 1e-12 && Math.Abs(gh - 18) < 1e-12);

        // --- basis is orthonormal and right handed; default up is world Z
        r = new CameraRecord { Position = new Point3d(3, -7, 2), Target = new Point3d(-1, 4, 5), RollDegrees = 17 };
        s = CameraSolver.Solve(r);
        Near("forward unit", s.Forward.Length, 1, 1e-12);
        Near("up unit", s.Up.Length, 1, 1e-12);
        Near("forward.up", s.Forward * s.Up, 0, 1e-12);
        Check("right = forward x up", (Vector3d.CrossProduct(s.Forward, s.Up) - s.Right).Length < 1e-12);
        Near("roll round trip", CameraSolver.RollFromUp(s.Forward, r.UpVector, s.Up), 17, 1e-9);
        r.RollDegrees = 0;
        s = CameraSolver.Solve(r);
        Near("no roll -> right is horizontal", s.Right.Z, 0, 1e-12);
        Check("no roll -> up points up", s.Up.Z > 0);

        // --- shift: asymmetric frustum, the camera does not rotate
        r = new CameraRecord { Position = Point3d.Origin, Target = new Point3d(0, 10, 0), FocalLength = 24, OutputWidth = 3000, OutputHeight = 2000 };
        SolvedCamera unshifted = CameraSolver.Solve(r);
        r.ShiftVPercent = 25; r.ShiftHPercent = -10;
        s = CameraSolver.Solve(r);
        Check("shift keeps direction", (s.Forward - unshifted.Forward).Length < 1e-15 && (s.Up - unshifted.Up).Length < 1e-15);
        Near("shift keeps frame width", s.TanRight - s.TanLeft, unshifted.TanRight - unshifted.TanLeft, 1e-15);
        Near("shift keeps frame height", s.TanTop - s.TanBottom, unshifted.TanTop - unshifted.TanBottom, 1e-15);
        Near("vertical shift 25% of frame height", (s.TanTop + s.TanBottom) / 2, 0.25 * (s.TanTop - s.TanBottom), 1e-15);
        Near("horizontal shift -10% of frame width", (s.TanLeft + s.TanRight) / 2, -0.10 * (s.TanRight - s.TanLeft), 1e-15);
        Check("frustum is asymmetric", Math.Abs(s.TanTop + s.TanBottom) > 1e-3);
        double u, v;
        Project(s, s.Location + s.Forward * 5, out u, out v);
        Near("optical axis lands 25% below centre", v, 0.25, 1e-12);
        Near("optical axis lands 10% right of centre", u, 0.60, 1e-12);

        // --- auto vertical: level camera, vertical lines stay vertical, composition centre preserved
        r = new CameraRecord
        {
            Position = new Point3d(0, 0, 1.6), Target = new Point3d(2, 20, 9), FocalLength = 28,
            OutputWidth = 2000, OutputHeight = 2500, ShiftHPercent = 3,
        };
        SolvedCamera tilted = CameraSolver.Solve(r);
        r.AutoVertical = true;
        s = CameraSolver.Solve(r);
        Check("auto vertical applied", s.AutoVerticalApplied && s.Warning == null);
        Near("levelled: forward is horizontal", s.Forward.Z, 0, 1e-12);
        Check("levelled: up is world Z", (s.Up - Vector3d.ZAxis).Length < 1e-12);
        Check("auto vertical produces upward shift", s.EffectiveShiftVPercent > 1);
        // a world-vertical line must project to a constant horizontal image coordinate
        double u1, v1, u2, v2;
        Project(s, new Point3d(4, 15, 0), out u1, out v1);
        Project(s, new Point3d(4, 15, 30), out u2, out v2);
        Near("vertical line stays vertical", u1, u2, 1e-12);
        Project(tilted, new Point3d(4, 15, 0), out u1, out v1);
        Project(tilted, new Point3d(4, 15, 30), out u2, out v2);
        Check("(control) vertical line converges without auto vertical", Math.Abs(u1 - u2) > 1e-3);
        // the original centre-of-frame ray stays in the centre of the frame
        Point3d centre = tilted.PointAt((tilted.TanLeft + tilted.TanRight) / 2, (tilted.TanBottom + tilted.TanTop) / 2, 12);
        Project(s, centre, out u, out v);
        Near("composition centre preserved (u)", u, 0.5, 1e-12);
        Near("composition centre preserved (v)", v, 0.5, 1e-12);
        Near("focal unchanged by auto vertical", s.FocalLength, 28, 0);

        // --- auto vertical refuses near-vertical aims instead of producing nonsense
        r = new CameraRecord { Position = Point3d.Origin, Target = new Point3d(0, 0.1, 10), AutoVertical = true };
        s = CameraSolver.Solve(r);
        Check("steep aim -> warning, not applied", !s.AutoVerticalApplied && s.Warning != null);

        // --- degenerate aim straight up without auto vertical still gives a valid basis
        r = new CameraRecord { Position = Point3d.Origin, Target = new Point3d(0, 0, 10) };
        s = CameraSolver.Solve(r);
        Check("straight up basis valid", Math.Abs(s.Right.Length - 1) < 1e-12 && Math.Abs(s.Up.Length - 1) < 1e-12 && Math.Abs(s.Forward * s.Up) < 1e-12);

        // --- pose round trip (what Push -> Pull / Named View import relies on)
        r = new CameraRecord
        {
            Position = new Point3d(12.5, -3, 4), Target = new Point3d(-2, 9, 1), RollDegrees = -8, FocalLength = 45,
            ShiftHPercent = 6, ShiftVPercent = -14, OutputWidth = 1600, OutputHeight = 1200, SensorWidth = 43.8, SensorHeight = 32.9,
        };
        s = CameraSolver.Solve(r);
        var back = new CameraRecord { OutputWidth = 1600, OutputHeight = 1200, SensorWidth = 43.8, SensorHeight = 32.9 };
        CameraSolver.ApplyPose(back, s.ToPose(), r.TargetDistance);
        Near("round trip focal", back.FocalLength, 45, 1e-9);
        Near("round trip shift H", back.ShiftHPercent, 6, 1e-9);
        Near("round trip shift V", back.ShiftVPercent, -14, 1e-9);
        Near("round trip roll", back.RollDegrees, -8, 1e-9);
        Check("round trip target", back.Target.DistanceTo(r.Target) < 1e-9);
        Check("round trip pose equal", FramePose.Approximately(CameraSolver.Solve(back).ToPose(), s.ToPose()));

        // --- auto-vertical camera survives a pose round trip as a level, shifted camera
        r = new CameraRecord { Position = new Point3d(0, 0, 1.6), Target = new Point3d(0, 20, 8), AutoVertical = true };
        s = CameraSolver.Solve(r);
        back = new CameraRecord { AutoVertical = true };
        CameraSolver.ApplyPose(back, s.ToPose(), 20);
        Check("auto vertical kept for level pose", back.AutoVertical);
        Check("auto vertical round trip pose equal", FramePose.Approximately(CameraSolver.Solve(back).ToPose(), s.ToPose()));

        // --- pose comparison tolerance is absolute, not relative to the distance from the origin
        FramePose geo = CameraSolver.Solve(new CameraRecord { Position = new Point3d(2.6e6, 1.2e6, 450), Target = new Point3d(2.6e6, 1.2e6 + 50, 450) }).ToPose();
        FramePose geoMoved = geo; geoMoved.Location = geo.Location + new Vector3d(0.5, 0, 0);
        Check("georeferenced: 0.5 unit move is a change", !FramePose.Approximately(geo, geoMoved, 1e-5));
        geoMoved.Location = geo.Location + new Vector3d(1e-6, 0, 0);
        Check("georeferenced: sub-tolerance move is equal", FramePose.Approximately(geo, geoMoved, 1e-5));
        Check("pose equal to itself (default tolerance)", FramePose.Approximately(geo, geo));

        // --- viewport fitting: the output frame is the inscribed rectangle of the fitted viewport frustum
        r = new CameraRecord { FocalLength = 30, ShiftVPercent = 20, ShiftHPercent = 5, OutputWidth = 1000, OutputHeight = 1500 };
        s = CameraSolver.Solve(r);
        foreach (double viewAspect in new[] { 0.5, 2.0 / 3, 1.0, 1.7, 3.0 })
        {
            double l, rt, b, t, il, ir, ib, it;
            CameraSolver.FrustumForFrame(s, viewAspect, out l, out rt, out b, out t);
            Near("fitted frustum has view aspect " + viewAspect, (rt - l) / (t - b), viewAspect, 1e-12);
            CameraSolver.RenderRegion(l, rt, b, t, r.OutputAspect, out il, out ir, out ib, out it);
            Check("rendered region == camera frame @ " + viewAspect,
                Math.Abs(il - s.TanLeft) < 1e-12 && Math.Abs(ir - s.TanRight) < 1e-12 && Math.Abs(ib - s.TanBottom) < 1e-12 && Math.Abs(it - s.TanTop) < 1e-12);
        }

        // --- Rhino's aspect rule, measured in Rhino 8.37 via ViewportInfo.FrustumAspect
        {
            double l, rt, b, t;
            CameraSolver.RenderRegion(-1.384, 1.384, -0.6, 1.4, 410.0 / 653.0, out l, out rt, out b, out t);
            Check("render region landscape->portrait matches Rhino", Math.Abs(l + 1.0) < 1e-3 && Math.Abs(rt - 1.0) < 1e-3 && Math.Abs(b + 1.193) < 1e-3 && Math.Abs(t - 1.993) < 1e-3, l + " " + rt + " " + b + " " + t);
            CameraSolver.RenderRegion(-1.384, 1.384, -1, 1, 16.0 / 9.0, out l, out rt, out b, out t);
            Check("render region 1.384 -> 16:9 matches Rhino", Math.Abs(l + 1.778) < 1e-3 && Math.Abs(rt - 1.778) < 1e-3 && Math.Abs(b + 1) < 1e-9 && Math.Abs(t - 1) < 1e-9);
            Check("16:9 frame exceeds a 1.384 view", CameraSolver.FrameExceedsView(16.0 / 9.0, 1.384));
            Check("portrait frame taller than a landscape view", CameraSolver.FrameExceedsView(410.0 / 653.0, 1.384));
            Check("16:9 frame fits a 2:1 view", !CameraSolver.FrameExceedsView(16.0 / 9.0, 2.0));
        }

        // --- which cameras Rhino Render (Cycles) reproduces exactly
        {
            var lv = new CameraRecord { Position = new Point3d(0, 0, 1.6), Target = new Point3d(0, 20, 1.6), ShiftVPercent = 12 };
            SolvedCamera ls = CameraSolver.Solve(lv);
            Check("level camera with V shift: level", ls.IsLevel);
            Check("level camera with V shift: Rhino Render ok", ls.RhinoRenderLimitation == null);
            lv.ShiftHPercent = 5;
            Check("H shift flagged for Rhino Render", CameraSolver.Solve(lv).RhinoRenderLimitation != null);
            var tilt = new CameraRecord { Position = new Point3d(0, 0, 1.6), Target = new Point3d(0, 20, 9), ShiftVPercent = 12 };
            Check("tilted camera with V shift flagged", CameraSolver.Solve(tilt).RhinoRenderLimitation != null);
            tilt.ShiftVPercent = 0;
            Check("tilted camera without shift ok", CameraSolver.Solve(tilt).RhinoRenderLimitation == null);
            tilt.AutoVertical = true;
            SolvedCamera av = CameraSolver.Solve(tilt);
            Check("auto-vertical camera is level and ok", av.IsLevel && av.RhinoRenderLimitation == null);
        }

        // --- near / far clipping planes: parallel to the film plane, normals point to the kept side
        {
            var cr = new CameraRecord { Position = new Point3d(3, -7, 2), Target = new Point3d(-1, 4, 5), RollDegrees = 11, ShiftVPercent = 20 };
            SolvedCamera cs = CameraSolver.Solve(cr);
            Plane np, fp;
            cs.ClipPlanes(5, 40, out np, out fp);
            Check("near plane normal = forward", (np.ZAxis - cs.Forward).Length < 1e-12);
            Check("far plane normal = -forward", (fp.ZAxis + cs.Forward).Length < 1e-12);
            Near("near plane at distance", (np.Origin - cs.Location) * cs.Forward, 5, 1e-12);
            Near("far plane at distance", (fp.Origin - cs.Location) * cs.Forward, 40, 1e-12);
            // A point is kept when it lies on the positive side of both planes (Rhino clipping-plane convention).
            Func<Point3d, bool> kept = p => (p - np.Origin) * np.ZAxis >= 0 && (p - fp.Origin) * fp.ZAxis >= 0;
            Point3d off = cs.Location + cs.Right * 0.3 + cs.Up * -0.2;   // off-axis points measure depth along Forward
            Check("point at depth 2 clipped", !kept(off + cs.Forward * 2));
            Check("point at depth 20 kept", kept(off + cs.Forward * 20));
            Check("point at depth 60 clipped", !kept(off + cs.Forward * 60));
            Check("frame corners at depth 10 kept", Array.TrueForAll(cs.FrameCorners(10), p => kept(p)));

            double an, af;
            CameraSolver.AutoClipDistances(50, out an, out af);
            Near("auto near", an, 0.5, 1e-12);
            Near("auto far", af, 5000, 1e-9);
            CameraSolver.AutoClipDistances(0, out an, out af);
            Check("auto clip positive for zero distance", an > 0 && af > an);
        }

        // --- sanitising never leaves an unusable record
        r = new CameraRecord { FocalLength = double.NaN, SensorWidth = -1, OutputHeight = 0, Target = new Point3d(0, -10, 1.6) };
        r.Sanitize();
        s = CameraSolver.Solve(r);
        Check("sanitised record solves", s.Forward.IsValid && s.TanRight > s.TanLeft && s.TanTop > s.TanBottom);

        Console.WriteLine(_passed + " passed, " + _failed + " failed");
        return _failed == 0 ? 0 : 1;
    }
}
