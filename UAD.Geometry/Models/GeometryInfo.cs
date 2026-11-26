
using System.Collections.Generic;
namespace UAD.Geometry.Models
{
    public class GeometryInfo
    {
        // =====================================
        // 1. MODEL INFORMATION
        // =====================================

        public string PartName { get; set; }

        public string FilePath { get; set; }

        // =====================================
        // 2. BOUNDING BOX (mm)
        // =====================================

        public double MinX { get; set; }
        public double MinY { get; set; }
        public double MinZ { get; set; }

        public double MaxX { get; set; }
        public double MaxY { get; set; }
        public double MaxZ { get; set; }

        public double LengthX { get; set; }
        public double WidthY { get; set; }
        public double HeightZ { get; set; }

        // =====================================
        // 3. BODY INFORMATION
        // =====================================

        public int SolidBodyCount { get; set; }

        // =====================================
        // 4. FACE INFORMATION
        // =====================================

        public int FaceCount { get; set; }

        public int PlaneFaceCount { get; set; }

        public int CylinderFaceCount { get; set; }

        public int ConeFaceCount { get; set; }

        public int SphereFaceCount { get; set; }

        public int OtherFaceCount { get; set; }

        // =====================================
        // 5. EDGE INFORMATION
        // =====================================

        // EDGES
        public int EdgeCount { get; set; }
        public int VertexCount { get; set; }

        public int LineEdgeCount { get; set; }
        public int CircleEdgeCount { get; set; }
        public int EllipseEdgeCount { get; set; }
        public int OtherEdgeCount { get; set; }

        public double TotalEdgeLength { get; set; }

        // =====================================
        // 6. PHYSICAL INFORMATION
        // =====================================

        public double Volume { get; set; }

        // 7.CYLINDER ANALYSIS
        public int CylinderParameterCount { get; set; }

        public double MinCylinderDiameter { get; set; }

        public double MaxCylinderDiameter { get; set; }

        // 8.CYLINDER DETAILS
        public List<CylinderInfo> Cylinders { get; set; }
        public GeometryInfo()
        {
            Cylinders = new List<CylinderInfo>();
            // Khởi tạo danh sách lưu thông tin lỗ
            Holes = new List<HoleInfo>();
            Slots = new List<SlotInfo>();
            Chamfers = new List<ChamferInfo>();
            Fillets = new List<FilletInfo>();
        }

        public List<HoleInfo> Holes { get; set; }
        public List<SlotInfo> Slots { get; set; }
        public List<ChamferInfo> Chamfers { get; set; }
        public List<FilletInfo> Fillets { get; set; }

    }
}
namespace UAD.Geometry.Models
{
    public class CylinderInfo
    {
        public double Radius { get; set; }

        public double Diameter { get; set; }

        // AXIS ORIGIN (mm)
        public double OriginX { get; set; }
        public double OriginY { get; set; }
        public double OriginZ { get; set; }

        // AXIS DIRECTION
        public double DirectionX { get; set; }
        public double DirectionY { get; set; }
        public double DirectionZ { get; set; }

        public bool HasAxialExtent { get; set; }
        public double AxialStartMm { get; set; }
        public double AxialEndMm { get; set; }
        public bool VerifiedHoleTopology { get; set; }
        public bool IsExteriorCylinder { get; set; }
    }

    public class HoleInfo
    {
        public string FeatureName { get; set; }
        public string HoleWizardType { get; set; }

        // Phân loại
        public bool IsThrough { get; set; }
        public bool IsBlind { get; set; }
        public bool IsStepped { get; set; }
        public bool IsThreaded { get; set; }
        public bool IsCounterbore { get; set; }
        public bool IsCountersink { get; set; }

        // Kích thước lỗ chính (mm)
        public double Diameter { get; set; }
        public double Depth { get; set; }

        // Counterbore (mm)
        public double CounterboreDiameter { get; set; }
        public double CounterboreDepth { get; set; }
        // Direction from the shoulder to the mouth relative to AxisDirection.
        public int CounterboreOpeningSign { get; set; }

        // Countersink (mm và độ)
        public double CountersinkDiameter { get; set; }
        public double CountersinkAngle { get; set; }

        // Ren
        public double ThreadDiameter { get; set; }
        public double ThreadDepth { get; set; }
        public double ThreadTerminationDiameter { get; set; }
        public string ThreadClass { get; set; }

        // Axis center in model coordinates (mm), used to attach drawing leaders.
        public double CenterX { get; set; }
        public double CenterY { get; set; }
        public double CenterZ { get; set; }
        public double AxisDirectionX { get; set; }
        public double AxisDirectionY { get; set; }
        public double AxisDirectionZ { get; set; }
        public bool HasCenterLocation { get; set; }
        public object TargetEdge { get; set; }
    }

    public class SlotInfo
    {
        public double RadiusMm { get; set; }
        public double CenterDistanceMm { get; set; }
        public double OverallLengthMm { get; set; }
        public double DepthMm { get; set; }
        public bool IsThrough { get; set; }
        public double CenterX { get; set; }
        public double CenterY { get; set; }
        public double CenterZ { get; set; }
        public double Arc1X { get; set; }
        public double Arc1Y { get; set; }
        public double Arc1Z { get; set; }
        public double Arc2X { get; set; }
        public double Arc2Y { get; set; }
        public double Arc2Z { get; set; }
        public double AxisDirectionX { get; set; }
        public double AxisDirectionY { get; set; }
        public double AxisDirectionZ { get; set; }
        public List<object> TargetEdges { get; set; }

        public SlotInfo()
        {
            TargetEdges = new List<object>();
        }
    }

    public class ChamferInfo
    {
        public string FeatureName { get; set; }
        public double SizeMm { get; set; }
        public double SecondSizeMm { get; set; }
        public double AngleDegrees { get; set; }
        public int EdgeCount { get; set; }
        public bool IsAround { get; set; }
        public object[] TargetEdges { get; set; }
    }
}






