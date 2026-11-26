using UAD.JIS.Standards;

namespace UAD.JIS.Annotations
{
    public static class JISAnnotationRules
    {
        public static string GetDrawingStandardNote()
        {
            return JISStandard.Designation + " | " + JISStandard.ProjectionMethod +
                " PROJECTION | DIMENSIONS IN " + JISStandard.LinearUnit;
        }

        public static string FormatChamferNote(double sizeMm, double angleDegrees, bool around)
        {
            return UAD.JIS.Dimensions.JISDimensionRules.FormatChamfer(sizeMm, angleDegrees, around);
        }
    }
}
