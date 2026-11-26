using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SolidWorks.Interop.sldworks;
using UAD.Geometry.Features;
using UAD.Geometry.Measurements;
using UAD.Geometry.Models;

namespace UAD.Geometry.Rules
{
    /// <summary>
    /// Converts measured geometry into manufacturing-dimension recommendations.
    /// It does not equate a cylindrical face with a hole: unclassified surfaces
    /// are returned as review candidates and must not be auto-dimensioned as holes.
    /// </summary>
    public class MachiningDimensionPlanner
    {
        private const double MillimeterTolerance = 0.02;
        private const double AxisTolerance = 0.9999;
        private const double CollinearityToleranceMm = 0.05;

        public MachiningDimensionPlan CreatePlan(ModelDoc2 model)
        {
            if (model == null) throw new ArgumentNullException(nameof(model));
            GeometryInfo geometry = new BoundingBoxCalculator().Calculate(model);
            new HoleAnalyzer().Analyze(model, geometry);
            new ChamferAnalyzer().Analyze(model, geometry);
            new FilletAnalyzer().Analyze(model, geometry);
            return CreatePlan(geometry);
        }
        public MachiningDimensionPlan CreatePlan(GeometryInfo geometry)
        {
            if (geometry == null) throw new ArgumentNullException(nameof(geometry));
            var plan = new MachiningDimensionPlan();
            AddOverallExtents(geometry, plan);
            AddHoleDimensions(geometry, plan);
            AddCylindricalCandidates(geometry, plan);
            AddChamferDimensions(geometry, plan);
            AddFilletDimensions(geometry, plan);
            ClassifyProcessCandidate(geometry, plan);
            AddCoverageNotes(geometry, plan);
            return plan;
        }

        private static void AddOverallExtents(GeometryInfo geometry, MachiningDimensionPlan plan)
        {
            AddExtent(plan, "Overall X extent", "X", geometry.LengthX);
            AddExtent(plan, "Overall Y extent", "Y", geometry.WidthY);
            AddExtent(plan, "Overall Z extent", "Z", geometry.HeightZ);
        }

        private static void AddExtent(MachiningDimensionPlan plan, string label, string axis, double value)
        {
            if (!IsPositiveFinite(value)) return;
            plan.Dimensions.Add(new ManufacturingDimension
            {
                Kind = MachiningDimensionKind.OverallExtent,
                Evidence = DimensionEvidence.BoundingBox,
                Label = label,
                Axis = axis,
                ValueMm = value,
                Callout = value.ToString("0.###", CultureInfo.InvariantCulture),
                InstanceCount = 1
            });
        }

        private static void AddHoleDimensions(GeometryInfo geometry, MachiningDimensionPlan plan)
        {
            if (geometry.Holes == null) return;
            var validHoles = geometry.Holes.Where(h => h != null && IsPositiveFinite(h.Diameter) ||
                h != null && (h.IsCounterbore || h.IsCountersink || h.IsThreaded)).ToList();
            foreach (var group in validHoles.GroupBy(HoleGroupKey))
            {
                HoleInfo hole = group.First();
                string count = group.Count().ToString(CultureInfo.InvariantCulture) + "X ";
                string callout = BuildHoleCallout(hole, count);
                plan.Dimensions.Add(new ManufacturingDimension
                {
                    Kind = hole.IsThreaded ? MachiningDimensionKind.ThreadCallout : MachiningDimensionKind.HoleCallout,
                    Evidence = DimensionEvidence.VerifiedTopology,
                    Label = hole.IsCounterbore ? "Counterbore" : hole.IsCountersink ? "Countersink" : hole.IsThreaded ? "Thread" : "Hole",
                    Callout = callout,
                    SourceFeature = hole.FeatureName,
                    ValueMm = hole.Diameter,
                    SecondaryValueMm = hole.IsCounterbore ? hole.CounterboreDiameter : hole.CountersinkDiameter,
                    InstanceCount = group.Count(),
                    RequiresReview = false
                });

                foreach (HoleInfo instance in group)
                {
                    if (!HasHoleLocation(instance)) continue;
                    plan.Dimensions.Add(new ManufacturingDimension
                    {
                        Kind = MachiningDimensionKind.HoleLocation,
                        Evidence = DimensionEvidence.VerifiedTopology,
                        Label = "Hole center from model datum",
                        Callout = BuildTransverseLocation(instance),
                        SourceFeature = instance.FeatureName,
                        Xmm = instance.CenterX,
                        Ymm = instance.CenterY,
                        Zmm = instance.CenterZ,
                        InstanceCount = 1,
                        RequiresReview = true,
                        ReviewReason = "Choose the drawing datum and projected view before placing center coordinates."
                    });
                }
                if (hole.IsBlind && IsPositiveFinite(hole.Depth)) AddHoleDepth(plan, hole, "Blind hole depth", hole.Depth);
            }
        }

        private static string HoleGroupKey(HoleInfo hole)
        {
            return string.Join("|", new[] { hole.IsCounterbore.ToString(), hole.IsCountersink.ToString(),
                hole.IsThreaded.ToString(), R(hole.Diameter), R(hole.CounterboreDiameter),
                R(hole.CounterboreDepth), R(hole.CountersinkDiameter), R(hole.CountersinkAngle),
                R(hole.ThreadDiameter), hole.ThreadClass ?? "" });
        }

        private static string BuildHoleCallout(HoleInfo hole, string count)
        {
            if (hole.IsThreaded)
            {
                string thread = string.IsNullOrWhiteSpace(hole.ThreadClass) ? "THREAD" : hole.ThreadClass;
                return count + thread + (hole.ThreadDepth > 0 ? " DEPTH " + F(hole.ThreadDepth) : "");
            }
            string suffix = hole.IsThrough ? " THRU" : hole.IsBlind && hole.Depth > 0 ? " DEPTH " + F(hole.Depth) : "";
            if (hole.IsCounterbore)
                return count + "Ø" + F(hole.Diameter) + suffix + "; C'BORE Ø" + F(hole.CounterboreDiameter) +
                    " × " + F(hole.CounterboreDepth) + " DEEP";
            if (hole.IsCountersink)
                return count + "Ø" + F(hole.Diameter) + suffix + "; CSK Ø" + F(hole.CountersinkDiameter) +
                    " × " + F(hole.CountersinkAngle) + "°";
            return count + "Ø" + F(hole.Diameter) + suffix;
        }

        private static void AddHoleDepth(MachiningDimensionPlan plan, HoleInfo hole, string label, double depth)
        {
            plan.Dimensions.Add(new ManufacturingDimension
            {
                Kind = MachiningDimensionKind.HoleDepth,
                Evidence = DimensionEvidence.VerifiedTopology,
                Label = label,
                Callout = F(depth) + " DEEP",
                SourceFeature = hole.FeatureName,
                ValueMm = depth,
                InstanceCount = 1
            });
        }

        private static void AddCylindricalCandidates(GeometryInfo geometry, MachiningDimensionPlan plan)
        {
            if (geometry.Cylinders == null || geometry.Cylinders.Count == 0) return;
            var groups = new List<List<CylinderInfo>>();
            foreach (CylinderInfo cylinder in geometry.Cylinders.Where(c => c != null && IsPositiveFinite(c.Diameter) && !c.VerifiedHoleTopology))
            {
                List<CylinderInfo> group = groups.FirstOrDefault(g =>
                    Math.Abs(g[0].Diameter - cylinder.Diameter) <= MillimeterTolerance &&
                    SameAxisDirection(g[0], cylinder));
                if (group == null) { group = new List<CylinderInfo>(); groups.Add(group); }
                group.Add(cylinder);
            }

            foreach (List<CylinderInfo> group in groups)
            {
                CylinderInfo cylinder = group[0];
                if (group.Count == 0) continue;
                plan.Dimensions.Add(new ManufacturingDimension
                {
                    Kind = MachiningDimensionKind.CylindricalDiameterCandidate,
                    Evidence = DimensionEvidence.GeometricCandidate,
                    Label = "Unclassified cylindrical surface diameter",
                    Callout = "Ø" + F(cylinder.Diameter),
                    Axis = AxisName(cylinder),
                    ValueMm = cylinder.Diameter,
                    InstanceCount = group.Count,
                    RequiresReview = true,
                    ReviewReason = "Topology has not established whether this surface is a bore, shaft, boss, or counterbore."
                });
            }

            AddAxialStationCandidates(geometry.Cylinders, plan);
            AddCenterlineCandidates(geometry.Cylinders, plan);
        }

        private static void AddAxialStationCandidates(List<CylinderInfo> cylinders, MachiningDimensionPlan plan)
        {
            var eligible = cylinders.Where(c => c != null && !c.VerifiedHoleTopology && c.HasAxialExtent &&
                IsPositiveFinite(c.AxialEndMm - c.AxialStartMm)).ToList();
            var axes = new List<List<CylinderInfo>>();
            foreach (CylinderInfo cylinder in eligible)
            {
                List<CylinderInfo> axisGroup = axes.FirstOrDefault(g => SameAxisLine(g[0], cylinder));
                if (axisGroup == null) { axisGroup = new List<CylinderInfo>(); axes.Add(axisGroup); }
                axisGroup.Add(cylinder);
            }

            foreach (List<CylinderInfo> axisGroup in axes)
            {
                var stations = axisGroup.SelectMany(c => new[] { AbsoluteStation(c, c.AxialStartMm), AbsoluteStation(c, c.AxialEndMm) })
                    .OrderBy(v => v).Aggregate(new List<double>(), (list, value) =>
                    {
                        if (list.Count == 0 || Math.Abs(value - list[list.Count - 1]) > MillimeterTolerance) list.Add(value);
                        return list;
                    });
                if (stations.Count < 3) continue;
                for (int i = 1; i < stations.Count; i++)
                {
                    double distance = stations[i] - stations[i - 1];
                    if (!IsPositiveFinite(distance)) continue;
                    plan.Dimensions.Add(new ManufacturingDimension
                    {
                        Kind = MachiningDimensionKind.AxialStepCandidate,
                        Evidence = DimensionEvidence.GeometricCandidate,
                        Label = "Axial station spacing candidate",
                        Callout = F(distance),
                        Axis = AxisName(axisGroup[0]),
                        ValueMm = distance,
                        InstanceCount = 1,
                        RequiresReview = true,
                        ReviewReason = "Verify the station belongs to an external step, bore step, groove, or shoulder before drawing it."
                    });
                }
            }
        }

        private static void AddCenterlineCandidates(List<CylinderInfo> cylinders, MachiningDimensionPlan plan)
        {
            var groups = new List<List<CylinderInfo>>();
            foreach (CylinderInfo cylinder in cylinders.Where(c => c != null && IsPositiveFinite(c.Diameter)))
            {
                List<CylinderInfo> group = groups.FirstOrDefault(g => SameAxisLine(g[0], cylinder));
                if (group == null) { group = new List<CylinderInfo>(); groups.Add(group); }
                group.Add(cylinder);
            }
            foreach (List<CylinderInfo> group in groups)
            {
                CylinderInfo axis = group[0];
                plan.Dimensions.Add(new ManufacturingDimension
                {
                    Kind = MachiningDimensionKind.CenterlineCandidate,
                    Evidence = DimensionEvidence.GeometricCandidate,
                    Label = "Cylindrical centerline",
                    Callout = "CENTERLINE " + AxisName(axis),
                    Axis = AxisName(axis),
                    Xmm = axis.OriginX,
                    Ymm = axis.OriginY,
                    Zmm = axis.OriginZ,
                    InstanceCount = group.Count,
                    RequiresReview = true,
                    ReviewReason = "Confirm the projected view and whether this axis is a bore, shaft, or repeated feature centerline."
                });
            }
        }
        private static void AddChamferDimensions(GeometryInfo geometry, MachiningDimensionPlan plan)
        {
            if (geometry.Chamfers == null) return;
            foreach (var group in geometry.Chamfers.Where(c => c != null && IsPositiveFinite(c.SizeMm))
                .GroupBy(c => R(c.SizeMm) + "|" + R(c.SecondSizeMm) + "|" + R(c.AngleDegrees) + "|" + c.IsAround))
            {
                ChamferInfo chamfer = group.First();
                bool inferred = string.Equals(chamfer.FeatureName, "Conical chamfer face", StringComparison.OrdinalIgnoreCase);
                string text = Math.Abs(chamfer.AngleDegrees - 45.0) < 0.5 &&
                    Math.Abs(chamfer.SizeMm - chamfer.SecondSizeMm) < MillimeterTolerance
                    ? "C" + F(chamfer.SizeMm)
                    : F(chamfer.SizeMm) + " × " + F(chamfer.SecondSizeMm) + " at " + F(chamfer.AngleDegrees) + "°";
                if (chamfer.IsAround) text += " ALL AROUND";
                plan.Dimensions.Add(new ManufacturingDimension
                {
                    Kind = MachiningDimensionKind.ChamferCallout,
                    Evidence = inferred ? DimensionEvidence.GeometricCandidate : DimensionEvidence.NativeFeature,
                    Label = "Chamfer",
                    Callout = group.Count() > 1 ? group.Count().ToString(CultureInfo.InvariantCulture) + "X " + text : text,
                    SourceFeature = chamfer.FeatureName,
                    ValueMm = chamfer.SizeMm,
                    SecondaryValueMm = chamfer.AngleDegrees,
                    InstanceCount = group.Sum(c => Math.Max(1, c.EdgeCount)),
                    RequiresReview = inferred,
                    ReviewReason = inferred ? "Inferred from a conical face; confirm it is a chamfer rather than another conical feature." : null
                });
            }
        }

        private static void AddFilletDimensions(GeometryInfo geometry, MachiningDimensionPlan plan)
        {
            if (geometry.Fillets == null) return;
            var candidates = geometry.Fillets.Where(f => f != null && IsPositiveFinite(f.RadiusMm)).ToList();
            var geometricBlends = candidates.Where(f => !f.IsNativeFeature).ToList();
            if (geometricBlends.Count > 0) candidates = geometricBlends;
            foreach (var group in candidates
                .GroupBy(f => R(f.RadiusMm)))
            {
                FilletInfo fillet = group.First();
                plan.Dimensions.Add(new ManufacturingDimension
                {
                    Kind = MachiningDimensionKind.FilletRadiusCallout,
                    Evidence = fillet.IsNativeFeature ? DimensionEvidence.NativeFeature : DimensionEvidence.GeometricCandidate,
                    Label = "Fillet radius",
                    Callout = (group.Sum(f => Math.Max(1, f.EdgeCount)) > 1 ? group.Sum(f => Math.Max(1, f.EdgeCount)).ToString(CultureInfo.InvariantCulture) + "X " : "") + "R" + F(fillet.RadiusMm),
                    SourceFeature = fillet.FeatureName,
                    ValueMm = fillet.RadiusMm,
                    InstanceCount = group.Sum(f => Math.Max(1, f.EdgeCount)),
                    RequiresReview = !fillet.IsNativeFeature,
                    ReviewReason = fillet.IsNativeFeature ? null : "Torus-face candidate; confirm this is a fillet and select a suitable view."
                });
            }
        }

        private static void ClassifyProcessCandidate(GeometryInfo geometry, MachiningDimensionPlan plan)
        {
            var cylinders = geometry.Cylinders == null ? new List<CylinderInfo>() :
                geometry.Cylinders.Where(c => c != null && IsPositiveFinite(c.Diameter) && !c.VerifiedHoleTopology).ToList();
            if (cylinders.Count >= 2)
            {
                var coaxialGroups = new List<List<CylinderInfo>>();
                foreach (CylinderInfo cylinder in cylinders)
                {
                    List<CylinderInfo> group = coaxialGroups.FirstOrDefault(g => SameAxisLine(g[0], cylinder));
                    if (group == null) { group = new List<CylinderInfo>(); coaxialGroups.Add(group); }
                    group.Add(cylinder);
                }
                int coaxialCount = coaxialGroups.Count == 0 ? 0 : coaxialGroups.Max(g => g.Count);
                if (coaxialCount >= 2 && coaxialCount * 2 >= cylinders.Count)
                {
                    plan.ProcessCandidate = ManufacturingProcessCandidate.TurningCandidate;
                    plan.ProcessReason = "Most cylindrical faces share a coaxial line; verify they are external rotational surfaces rather than bores.";
                    return;
                }
            }
            if (geometry.PlaneFaceCount > 0 || cylinders.Count > 0)
            {
                plan.ProcessCandidate = ManufacturingProcessCandidate.MillingOrPrismaticCandidate;
                plan.ProcessReason = "Planar and/or cylindrical geometry is present; machining setup and feature roles remain unverified.";
                return;
            }
            plan.ProcessCandidate = ManufacturingProcessCandidate.Unknown;
            plan.ProcessReason = "Insufficient recognized geometry to suggest a process.";
        }

        private static void AddCoverageNotes(GeometryInfo geometry, MachiningDimensionPlan plan)
        {
            if (geometry.Holes == null || geometry.Holes.Count == 0)
                plan.Notes.Add("No holes were topology-verified. Do not infer hole callouts from cylinder diameter alone.");
            if (geometry.Cylinders != null && geometry.Cylinders.Any(c => c != null) &&
                (geometry.Holes == null || geometry.Holes.Count == 0))
                plan.Notes.Add("Unclassified cylindrical faces are listed only as review candidates; blind/through, internal/external, and thread status need stronger topology or native feature evidence.");
            plan.Notes.Add("Pocket and groove dimensions require a recognized closed pocket or groove with verified shoulder faces; they remain candidates until that topology analysis is added.");
            plan.Notes.Add("Thread callouts require native thread or Hole Wizard metadata; smooth imported cylinders do not prove a thread.");
            plan.Notes.Add("Hidden bores and internal grooves need a section view; this plan does not create section views.");
            plan.Notes.Add("Automatic placement still needs drawing-view selection, datum selection, and collision/duplicate checks.");
        }

        private static string BuildTransverseLocation(HoleInfo hole)
        {
            double ax = Math.Abs(hole.AxisDirectionX), ay = Math.Abs(hole.AxisDirectionY), az = Math.Abs(hole.AxisDirectionZ);
            if (ax >= ay && ax >= az)
                return "Y " + F(hole.CenterY) + "; Z " + F(hole.CenterZ);
            if (ay >= ax && ay >= az)
                return "X " + F(hole.CenterX) + "; Z " + F(hole.CenterZ);
            return "X " + F(hole.CenterX) + "; Y " + F(hole.CenterY);
        }
        private static bool HasHoleLocation(HoleInfo hole)
        {
            if (!hole.HasCenterLocation) return false;
            double ax = Math.Abs(hole.AxisDirectionX), ay = Math.Abs(hole.AxisDirectionY), az = Math.Abs(hole.AxisDirectionZ);
            return Math.Max(ax, Math.Max(ay, az)) >= 0.9999;
        }

        private static double AbsoluteStation(CylinderInfo cylinder, double localStation)
        {
            double ax = cylinder.DirectionX, ay = cylinder.DirectionY, az = cylinder.DirectionZ;
            double dominant = Math.Abs(ax) >= Math.Abs(ay) && Math.Abs(ax) >= Math.Abs(az) ? ax :
                Math.Abs(ay) >= Math.Abs(az) ? ay : az;
            double sign = dominant < 0 ? -1.0 : 1.0;
            return sign * (cylinder.OriginX * ax + cylinder.OriginY * ay + cylinder.OriginZ * az + localStation);
        }
        private static bool SameAxisDirection(CylinderInfo a, CylinderInfo b)
        {
            double al = Math.Sqrt(a.DirectionX * a.DirectionX + a.DirectionY * a.DirectionY + a.DirectionZ * a.DirectionZ);
            double bl = Math.Sqrt(b.DirectionX * b.DirectionX + b.DirectionY * b.DirectionY + b.DirectionZ * b.DirectionZ);
            if (al <= 0 || bl <= 0) return false;
            double dot = Math.Abs((a.DirectionX * b.DirectionX + a.DirectionY * b.DirectionY + a.DirectionZ * b.DirectionZ) / (al * bl));
            return dot >= AxisTolerance;
        }

        private static bool SameAxisLine(CylinderInfo a, CylinderInfo b)
        {
            if (!SameAxisDirection(a, b)) return false;
            return PointLineDistance(a, b.OriginX, b.OriginY, b.OriginZ) <= CollinearityToleranceMm;
        }

        private static double PointLineDistance(CylinderInfo line, double x, double y, double z)
        {
            double dx = x - line.OriginX, dy = y - line.OriginY, dz = z - line.OriginZ;
            double cx = dy * line.DirectionZ - dz * line.DirectionY;
            double cy = dz * line.DirectionX - dx * line.DirectionZ;
            double cz = dx * line.DirectionY - dy * line.DirectionX;
            return Math.Sqrt(cx * cx + cy * cy + cz * cz);
        }

        private static string AxisName(CylinderInfo cylinder)
        {
            double x = Math.Abs(cylinder.DirectionX), y = Math.Abs(cylinder.DirectionY), z = Math.Abs(cylinder.DirectionZ);
            if (x >= y && x >= z) return "X";
            if (y >= x && y >= z) return "Y";
            return "Z";
        }

        private static bool IsPositiveFinite(double value)
        {
            return !double.IsNaN(value) && !double.IsInfinity(value) && value > 0;
        }

        private static string F(double value) { return value.ToString("0.###", CultureInfo.InvariantCulture); }
        private static string R(double value) { return Math.Round(value, 2).ToString("0.##", CultureInfo.InvariantCulture); }
    }
}










