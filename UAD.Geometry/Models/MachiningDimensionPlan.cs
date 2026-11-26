using System;
using System.Collections.Generic;

namespace UAD.Geometry.Models
{
    public enum MachiningDimensionKind
    {
        OverallExtent,
        CylindricalDiameterCandidate,
        AxialStepCandidate,
        CenterlineCandidate,
        HoleCallout,
        HoleLocation,
        HoleDepth,
        ThreadCallout,
        ChamferCallout,
        FilletRadiusCallout
    }

    public enum DimensionEvidence
    {
        BoundingBox,
        VerifiedTopology,
        NativeFeature,
        GeometricCandidate
    }

    public enum ManufacturingProcessCandidate
    {
        Unknown,
        TurningCandidate,
        MillingOrPrismaticCandidate,
        MixedOrGeneralCandidate
    }

    /// <summary>A suggested manufacturing dimension and the evidence behind it.</summary>
    public class ManufacturingDimension
    {
        public MachiningDimensionKind Kind { get; set; }
        public DimensionEvidence Evidence { get; set; }
        public string Label { get; set; }
        public string Callout { get; set; }
        public string SourceFeature { get; set; }
        public string Axis { get; set; }
        public double ValueMm { get; set; }
        public double SecondaryValueMm { get; set; }
        public double Xmm { get; set; }
        public double Ymm { get; set; }
        public double Zmm { get; set; }
        public int InstanceCount { get; set; }
        public bool RequiresReview { get; set; }
        public string ReviewReason { get; set; }
    }

    /// <summary>Dimensioning recommendations; only non-review items are safe for automatic placement.</summary>
    public class MachiningDimensionPlan
    {
        public MachiningDimensionPlan()
        {
            Dimensions = new List<ManufacturingDimension>();
            Notes = new List<string>();
        }

        public ManufacturingProcessCandidate ProcessCandidate { get; set; }
        public string ProcessReason { get; set; }
        public List<ManufacturingDimension> Dimensions { get; private set; }
        public List<string> Notes { get; private set; }
    }
}

