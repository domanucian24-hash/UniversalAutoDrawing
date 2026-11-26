namespace UAD.JIS.Standards
{
    /// <summary>Drawing-profile values based on the active JIS mechanical drawing standard.</summary>
    public static class JISStandard
    {
        public const string Designation = "JIS B 0001:2019";
        public const string ProjectionMethod = "THIRD ANGLE";
        public const bool UsesFirstAngleProjection = false;
        public const string LinearUnit = "mm";
        public const double BindingMarginMeters = 0.020;
        public const double OtherMarginMeters = 0.010;
    }
}
