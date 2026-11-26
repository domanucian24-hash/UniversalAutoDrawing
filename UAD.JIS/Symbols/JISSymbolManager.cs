using UAD.JIS.Standards;

namespace UAD.JIS.Symbols
{
    public static class JISSymbolManager
    {
        public static string GetProjectionSymbolLabel()
        {
            return JISStandard.ProjectionMethod + " PROJECTION";
        }

        public static string GetChamferSymbol(double sizeMm, double angleDegrees, bool around)
        {
            return UAD.JIS.Dimensions.JISDimensionRules.FormatChamfer(sizeMm, angleDegrees, around);
        }
    }
}
