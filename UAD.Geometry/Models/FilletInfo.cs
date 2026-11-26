namespace UAD.Geometry.Models
{
    public class FilletInfo
    {
        public string FeatureName { get; set; }
        public double RadiusMm { get; set; }
        public int EdgeCount { get; set; }
        public bool IsNativeFeature { get; set; }
        public object[] TargetEdges { get; set; }
    }
}
