using System;

namespace UAD.JIS.Projections
{
    /// <summary>Projection placement rules for JIS B 0001:2019 third-angle drawings.</summary>
    public enum JISProjectionSide
    {
        Unknown,
        Above,
        Below,
        Left,
        Right
    }

    public static class JISProjectionRules
    {
        /// <summary>
        /// Classifies a perpendicular view relative to its parent using the
        /// model-space camera normal and the parent's sheet-right/up vectors.
        /// This preserves third-angle placement after a view has been rotated.
        /// </summary>
        public static JISProjectionSide GetThirdAngleSide(double[] parentTransform, double[] childTransform)
        {
            if (parentTransform == null || childTransform == null ||
                parentTransform.Length < 9 || childTransform.Length < 9)
                return JISProjectionSide.Unknown;

            double right = Dot(
                childTransform[2], childTransform[5], childTransform[8],
                parentTransform[0], parentTransform[3], parentTransform[6]);
            double up = Dot(
                childTransform[2], childTransform[5], childTransform[8],
                parentTransform[1], parentTransform[4], parentTransform[7]);

            if (Math.Abs(right) >= 0.999 && Math.Abs(up) <= 0.05)
                return right > 0 ? JISProjectionSide.Right : JISProjectionSide.Left;
            if (Math.Abs(up) >= 0.999 && Math.Abs(right) <= 0.05)
                return up > 0 ? JISProjectionSide.Above : JISProjectionSide.Below;
            return JISProjectionSide.Unknown;
        }

        private static double Dot(double ax, double ay, double az, double bx, double by, double bz)
        {
            return ax * bx + ay * by + az * bz;
        }
    }
}
