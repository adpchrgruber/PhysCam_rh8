using System.Collections.Generic;

namespace PhysCam.Model
{
    /// <summary>Which composition guides are drawn in the frame (a flags set).</summary>
    [System.Flags]
    public enum GuideSet
    {
        None = 0,
        Thirds = 1,
        Centre = 2,
        Horizon = 4,
    }

    /// <summary>One guide line in normalised frame coordinates (u, v in [0, 1], origin bottom-left).</summary>
    public struct GuideSegment
    {
        public double U0, V0, U1, V1;
        public GuideSet Kind;

        public GuideSegment(double u0, double v0, double u1, double v1, GuideSet kind)
        {
            U0 = u0; V0 = v0; U1 = u1; V1 = v1; Kind = kind;
        }
    }

    /// <summary>
    /// Composition guides of a camera frame, independent of where the frame is drawn: the camera-view overlay and the
    /// overlay PNG both map these normalised segments onto their own rectangle, so they always agree.
    /// </summary>
    public static class CompositionGuides
    {
        /// <summary>Length of each arm of the centre mark, as a fraction of the frame's shorter side.</summary>
        public const double CentreArm = 0.03;

        public static List<GuideSegment> Segments(SolvedCamera s, GuideSet guides, double frameAspect)
        {
            var list = new List<GuideSegment>();
            if ((guides & GuideSet.Thirds) != 0)
            {
                for (int i = 1; i <= 2; i++)
                {
                    double f = i / 3.0;
                    list.Add(new GuideSegment(f, 0, f, 1, GuideSet.Thirds));
                    list.Add(new GuideSegment(0, f, 1, f, GuideSet.Thirds));
                }
            }
            if ((guides & GuideSet.Centre) != 0)
            {
                // Arms of equal drawn length: scale the horizontal arm by the frame's aspect.
                double aspect = frameAspect > 0 ? frameAspect : 1.0;
                double du = aspect >= 1 ? CentreArm / aspect : CentreArm;
                double dv = aspect >= 1 ? CentreArm : CentreArm * aspect;
                list.Add(new GuideSegment(0.5 - du, 0.5, 0.5 + du, 0.5, GuideSet.Centre));
                list.Add(new GuideSegment(0.5, 0.5 - dv, 0.5, 0.5 + dv, GuideSet.Centre));
            }
            if ((guides & GuideSet.Horizon) != 0 && s != null && !s.IsParallel)
            {
                double u0, v0, u1, v1;
                if (CameraHeight.HorizonInFrame(s, out u0, out v0, out u1, out v1))
                    list.Add(new GuideSegment(u0, v0, u1, v1, GuideSet.Horizon));
            }
            return list;
        }
    }
}
