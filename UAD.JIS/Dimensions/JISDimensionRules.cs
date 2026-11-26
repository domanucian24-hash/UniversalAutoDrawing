using System;
using System.Globalization;

namespace UAD.JIS.Dimensions
{
    /// <summary>Formatting rules for common mechanical drawing callouts.</summary>
    public static class JISDimensionRules
    {
        public static string FormatDiameter(double diameterMm)
        {
            return "\u2300" + FormatNumber(diameterMm);
        }

        public static string FormatChamfer(double sizeMm, double angleDegrees, bool around)
        {
            string size = FormatNumber(sizeMm);
            string callout = Math.Abs(angleDegrees - 45.0) <= 0.01
                ? "C" + size
                : size + " x " + FormatNumber(angleDegrees) + "\u00B0";
            return around ? callout + " Around" : callout;
        }

        public static string FormatCounterbore(int count, double diameterMm)
        {
            string prefix = count > 1 ? count.ToString(CultureInfo.InvariantCulture) + "- " : string.Empty;
            return prefix + FormatDiameter(diameterMm) + " C/Bore";
        }

        public static string FormatNumber(double value)
        {
            return value.ToString("0.###", CultureInfo.InvariantCulture);
        }
    }
}
