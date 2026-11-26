using System;
using System.Collections.Generic;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using UAD.Geometry.Models;

namespace UAD.Geometry.Features
{
    public class HoleAnalyzer
    {
        private const double MeterToMm = 1000.0;
        private const double GeometryToleranceMm = 0.05;
        private const double AxisToleranceMm = 0.05;
        private const double StandardToleranceMm = 0.15;

        private static readonly CounterboreStandard[] CounterboreStandards =
        {
            new CounterboreStandard("M1.6", 1.8, 4.0, 1.6),
            new CounterboreStandard("M2.5", 2.9, 5.5, 2.5),
            new CounterboreStandard("M3", 3.4, 6.5, 3.3),
            new CounterboreStandard("M4", 4.5, 8.0, 4.4),
            new CounterboreStandard("M5", 5.5, 9.5, 5.4),
            new CounterboreStandard("M6", 6.6, 11.0, 6.5),
            new CounterboreStandard("M8", 9.0, 14.0, 8.6),
            new CounterboreStandard("M10", 11.0, 17.5, 10.8),
            new CounterboreStandard("M12", 13.5, 20.0, 13.0),
            new CounterboreStandard("M14", 15.5, 23.0, 15.2),
            new CounterboreStandard("M16", 17.5, 26.0, 17.5),
            new CounterboreStandard("M18", 19.5, 29.0, 17.5),
            new CounterboreStandard("M20", 22.0, 32.0, 21.5),
            new CounterboreStandard("M22", 24.0, 35.0, 23.5),
            new CounterboreStandard("M24", 26.0, 38.0, 25.5),
            new CounterboreStandard("M27", 29.0, 42.0, 29.0),
            new CounterboreStandard("M30", 33.0, 48.0, 32.0)
        };

        public void Analyze(ModelDoc2 model, GeometryInfo info)
        {
            if (model == null)
                throw new ArgumentNullException("model");
            if (info == null)
                throw new ArgumentNullException("info");
            if (model.GetType() != (int)swDocumentTypes_e.swDocPART)
                throw new InvalidOperationException("Document must be a SolidWorks Part.");

            info.CylinderParameterCount = 0;
            info.MinCylinderDiameter = 0;
            info.MaxCylinderDiameter = 0;
            info.Cylinders.Clear();
            info.Holes.Clear();

            PartDoc part = (PartDoc)model;
            Array bodies = part.GetBodies2((int)swBodyType_e.swSolidBody, true) as Array;
            if (bodies == null)
                return;

            double minDiameter = double.MaxValue;
            double maxDiameter = 0;
            List<CylinderFace> cylinderFaces = new List<CylinderFace>();

            try
            {
                foreach (object bodyObject in bodies)
                {
                    try
                    {
                        Body2 body = bodyObject as Body2;
                        if (body == null) continue;
                        Array faces = body.GetFaces() as Array;
                        if (faces == null) continue;

                        foreach (object faceObject in faces)
                        {
                            Surface surface = null;
                            bool keptFace = false;
                            try
                            {
                                Face2 face = faceObject as Face2;
                                if (face == null) continue;
                                surface = face.GetSurface();
                                if (surface == null || !surface.IsCylinder()) continue;

                                Array parameters = surface.CylinderParams as Array;
                                if (parameters == null || parameters.Length < 7) continue;

                                double radiusMm = Convert.ToDouble(parameters.GetValue(6)) * MeterToMm;
                                Axis axis = new Axis(
                                    Convert.ToDouble(parameters.GetValue(0)) * MeterToMm,
                                    Convert.ToDouble(parameters.GetValue(1)) * MeterToMm,
                                    Convert.ToDouble(parameters.GetValue(2)) * MeterToMm,
                                    Convert.ToDouble(parameters.GetValue(3)),
                                    Convert.ToDouble(parameters.GetValue(4)),
                                    Convert.ToDouble(parameters.GetValue(5)));
                                CylinderFace cylinderFace = new CylinderFace(face, axis, radiusMm);
                                cylinderFaces.Add(cylinderFace);
                                keptFace = true;

                                CylinderInfo cylinder = new CylinderInfo();
                                cylinder.Radius = radiusMm;
                                cylinder.IsExteriorCylinder = !face.FaceInSurfaceSense();
                                cylinder.Diameter = radiusMm * 2.0;
                                cylinder.OriginX = axis.X;
                                cylinder.OriginY = axis.Y;
                                cylinder.OriginZ = axis.Z;
                                cylinder.DirectionX = axis.Dx;
                                cylinder.DirectionY = axis.Dy;
                                cylinder.DirectionZ = axis.Dz;
                                double axialStart, axialEnd;
                                if (TryGetAxialExtent(cylinderFace, out axialStart, out axialEnd))
                                {
                                    cylinder.HasAxialExtent = true;
                                    cylinder.AxialStartMm = axialStart;
                                    cylinder.AxialEndMm = axialEnd;
                                }
                                cylinderFace.Info = cylinder;
                                info.Cylinders.Add(cylinder);

                                if (cylinder.Diameter <= 0) continue;
                                info.CylinderParameterCount++;
                                if (cylinder.Diameter < minDiameter) minDiameter = cylinder.Diameter;
                                if (cylinder.Diameter > maxDiameter) maxDiameter = cylinder.Diameter;
                            }
                            finally
                            {
                                ComHelper.SafeRelease(surface);
                                if (!keptFace) ComHelper.SafeRelease(faceObject);
                            }
                        }
                    }
                    finally
                    {
                        ComHelper.SafeRelease(bodyObject);
                    }
                }

                if (info.CylinderParameterCount > 0)
                {
                    info.MinCylinderDiameter = minDiameter;
                    info.MaxCylinderDiameter = maxDiameter;
                }

                RecognizeCounterbores(cylinderFaces, info.Holes);
                RecognizeNonCounterboreSteppedHoles(cylinderFaces, info.Holes);
                RecognizeSimpleHoles(cylinderFaces, info.Holes);
                RecognizeIntersectingThreadHoles(cylinderFaces, info.Holes);
                RecognizeImportedMetricThreads(info.Holes);
            }
            finally
            {
                foreach (CylinderFace cylinderFace in cylinderFaces)
                {
                    ComHelper.SafeRelease(cylinderFace.Face);
                }
            }
        }

        private static void RecognizeImportedMetricThreads(List<HoleInfo> holes)
        {
            foreach (HoleInfo hole in holes)
            {
                if (hole.IsCounterbore || hole.IsCountersink || hole.IsThreaded ||
                    (!hole.IsThrough && !hole.IsBlind)) continue;

                // Imported STEP parts can represent threads by their nominal
                // minor diameter. Only accept the exact metric coarse profiles.
                double nominal = InferMetricThreadDiameter(hole.Diameter);
                if (nominal <= 0) continue;
                hole.ThreadDiameter = nominal;

                hole.IsThreaded = true;
                hole.FeatureName = "Geometry-recognized metric thread";
                hole.HoleWizardType = "Metric thread inferred from minor diameter";
            }
        }

        private static void RecognizeSimpleHoles(
            List<CylinderFace> cylinders, List<HoleInfo> holes)
        {
            foreach (CylinderFace cylinder in cylinders)
            {
                if (cylinder.Info.VerifiedHoleTopology) continue;

                // FaceInSurfaceSense distinguishes an inward-facing cylinder from an
                // outside cylindrical boss. Diameter-only classification is unsafe.
                if (cylinder.Info.IsExteriorCylinder) continue;

                Array edgeObjects = cylinder.Face.GetEdges() as Array;
                if (edgeObjects == null) continue;
                if (!cylinder.Info.HasAxialExtent)
                {
                    var mouths = new List<Tuple<Edge, double>>();
                    foreach (Edge edge in edgeObjects.OfType<Edge>())
                    {
                        if (!GetAdjacentFaces(edge).Any(face => !face.FaceInSurfaceSense() &&
                            (face.GetSurface() as Surface)?.IsCylinder() == true)) continue;
                        var trim = edge.GetCurveParams3();
                        var a = trim?.StartPoint as double[];
                        var b = trim?.EndPoint as double[];
                        if (a == null || b == null ||
                            a.Zip(b, (x, y) => (x - y) * (x - y)).Sum() > 1e-14) continue;
                        double station = Project(cylinder.Axis, a[0] * 1000, a[1] * 1000, a[2] * 1000);
                        if (mouths.All(mouth => Math.Abs(mouth.Item2 - station) > GeometryToleranceMm))
                            mouths.Add(Tuple.Create(edge, station));
                    }
                    // Two closed mouths on the curved outer skin identify a through-bore.
                    if (mouths.Count == 2)
                    {
                        holes.Add(new HoleInfo
                        {
                            FeatureName = "Cross-drilled through hole (two curved mouths)",
                            IsThrough = true,
                            Diameter = cylinder.RadiusMm * 2,
                            CenterX = cylinder.Axis.X, CenterY = cylinder.Axis.Y, CenterZ = cylinder.Axis.Z,
                            AxisDirectionX = cylinder.Axis.Dx, AxisDirectionY = cylinder.Axis.Dy,
                            AxisDirectionZ = cylinder.Axis.Dz, HasCenterLocation = true,
                            TargetEdge = mouths[0].Item1
                        });
                        cylinder.Info.VerifiedHoleTopology = true;
                    }
                    continue;
                }
                Edge startEdge = null, endEdge = null;
                CircleEdge startCircle = null, endCircle = null;
                double startSweep = 0, endSweep = 0;
                foreach (object edgeObject in edgeObjects)
                {
                    Edge edge = edgeObject as Edge;
                    CircleEdge circle;
                    if (edge == null || !TryGetCircleEdge(edge, out circle) ||
                        Math.Abs(circle.RadiusMm - cylinder.RadiusMm) > GeometryToleranceMm ||
                        !AreParallel(circle.AxisX, circle.AxisY, circle.AxisZ,
                            cylinder.Axis.Dx, cylinder.Axis.Dy, cylinder.Axis.Dz))
                        continue;

                    double station = Project(cylinder.Axis, circle.CenterX,
                        circle.CenterY, circle.CenterZ);
                    var trim = edge.GetCurveParams3();
                    if (trim == null) continue;
                    double sweep = trim.UMaxValue - trim.UMinValue;
                    if (Math.Abs(station - cylinder.Info.AxialStartMm) <= GeometryToleranceMm)
                    { startEdge = edge; startCircle = circle; startSweep += sweep; }
                    if (Math.Abs(station - cylinder.Info.AxialEndMm) <= GeometryToleranceMm)
                    { endEdge = edge; endCircle = circle; endSweep += sweep; }
                }
                // A cross-drilled bore has a noncircular intersection where it
                // opens through a curved exterior, so a circular rim is optional there.
                // Only inspect adjacent faces when startCircular != endCircular (avoids
                // thousands of wasted COM calls on normal through/blind holes).
                bool startCircular = startEdge != null && startSweep >= 2 * Math.PI - 0.0001;
                bool endCircular = endEdge != null && endSweep >= 2 * Math.PI - 0.0001;
                if (startCircular != endCircular)
                {
                    var curvedMouths = edgeObjects.OfType<Edge>().Where(edge =>
                        GetAdjacentFaces(edge).Any(face => !face.FaceInSurfaceSense() &&
                            (face.GetSurface() as Surface)?.IsCylinder() == true)).ToList();
                    if (curvedMouths.Count > 0)
                    {
                        Edge circularEdge = startCircular ? startEdge : endEdge;
                        CircleEdge circle = startCircular ? startCircle : endCircle;
                        bool through = IsOpenHoleMouth(circularEdge, cylinder.RadiusMm);
                        if (through || IsPlanarHoleBottom(circularEdge, cylinder.RadiusMm) || IsDrillPointBottom(circularEdge, circle))
                        {
                            holes.Add(new HoleInfo
                            {
                                FeatureName = "Cross-drilled hole (curved exterior)",
                                IsThrough = through, IsBlind = !through,
                                Diameter = cylinder.RadiusMm * 2,
                                Depth = cylinder.Info.AxialEndMm - cylinder.Info.AxialStartMm,
                                CenterX = circle.CenterX, CenterY = circle.CenterY, CenterZ = circle.CenterZ,
                                AxisDirectionX = cylinder.Axis.Dx, AxisDirectionY = cylinder.Axis.Dy,
                                AxisDirectionZ = cylinder.Axis.Dz, HasCenterLocation = true,
                                TargetEdge = through ? circularEdge : curvedMouths[0]
                            });
                            cylinder.Info.VerifiedHoleTopology = true;
                            continue;
                        }
                    }
                }

                if (startEdge == null || endEdge == null ||
                    startSweep < 2 * Math.PI - 0.0001 || endSweep < 2 * Math.PI - 0.0001 ||
                    cylinder.Info.AxialEndMm - cylinder.Info.AxialStartMm <= GeometryToleranceMm)
                    continue;

                bool startOpen = IsOpenHoleMouth(startEdge, cylinder.RadiusMm);
                bool endOpen = IsOpenHoleMouth(endEdge, cylinder.RadiusMm);
                if (!startOpen && !endOpen) continue;
                if (!startOpen && !IsPlanarHoleBottom(startEdge, cylinder.RadiusMm) &&
                    !IsDrillPointBottom(startEdge, startCircle)) continue;
                if (!endOpen && !IsPlanarHoleBottom(endEdge, cylinder.RadiusMm) &&
                    !IsDrillPointBottom(endEdge, endCircle)) continue;

                HoleInfo hole = new HoleInfo();
                hole.FeatureName = startOpen && endOpen
                    ? "Geometry-recognized through hole"
                    : "Geometry-recognized blind hole";
                hole.HoleWizardType = startOpen && endOpen
                    ? "Simple through hole (topology verified)"
                    : "Simple blind hole (topology verified)";
                hole.IsThrough = startOpen && endOpen;
                hole.IsBlind = startOpen != endOpen;
                hole.Diameter = cylinder.RadiusMm * 2.0;
                hole.Depth = cylinder.Info.AxialEndMm - cylinder.Info.AxialStartMm;
                hole.CenterX = startOpen ? startCircle.CenterX : endCircle.CenterX;
                hole.CenterY = startOpen ? startCircle.CenterY : endCircle.CenterY;
                hole.CenterZ = startOpen ? startCircle.CenterZ : endCircle.CenterZ;
                hole.AxisDirectionX = cylinder.Axis.Dx;
                hole.AxisDirectionY = cylinder.Axis.Dy;
                hole.AxisDirectionZ = cylinder.Axis.Dz;
                hole.HasCenterLocation = true;
                hole.TargetEdge = startOpen ? startEdge : endEdge;
                cylinder.Info.VerifiedHoleTopology = true;
                holes.Add(hole);
            }
        }

        private static void RecognizeNonCounterboreSteppedHoles(
            List<CylinderFace> cylinders, List<HoleInfo> holes)
        {
            for (int i = 0; i < cylinders.Count; i++)
            for (int j = i + 1; j < cylinders.Count; j++)
            {
                CylinderFace first = cylinders[i];
                CylinderFace second = cylinders[j];
                CylinderFace large = first.RadiusMm > second.RadiusMm ? first : second;
                CylinderFace small = ReferenceEquals(large, first) ? second : first;
                if (large.Info.VerifiedHoleTopology || small.Info.VerifiedHoleTopology ||
                    large.Info.IsExteriorCylinder || small.Info.IsExteriorCylinder ||
                    !AreCoaxial(large.Axis, small.Axis)) continue;

                double shoulder;
                Edge targetEdge;
                if (!TryFindPlanarShoulder(large, small, out shoulder, out targetEdge)) continue;
                double depth;
                if (!TryGetAxialBoundaryDistance(large, shoulder, out depth, out _) || depth <= GeometryToleranceMm)
                    continue;
                CounterboreStandard standard = FindStandard(small.RadiusMm * 2.0, large.RadiusMm * 2.0);
                if (standard != null && Math.Abs(depth - standard.CounterboreDepthMm) <= StandardToleranceMm)
                    continue; // Already recognized as a standard counterbore.
                if (!HasExteriorBoreMouth(small, large.Axis, shoulder)) continue;

                Edge mouthEdge = null;
                CircleEdge mouthCircle = null;
                Array largeEdges = large.Face.GetEdges() as Array;
                if (largeEdges == null) continue;
                foreach (object edgeObject in largeEdges)
                {
                    Edge edge = edgeObject as Edge;
                    CircleEdge circle;
                    if (edge == null || !TryGetCircleEdge(edge, out circle) ||
                        Math.Abs(circle.RadiusMm - large.RadiusMm) > GeometryToleranceMm ||
                        !AreParallel(circle.AxisX, circle.AxisY, circle.AxisZ,
                            large.Axis.Dx, large.Axis.Dy, large.Axis.Dz)) continue;
                    double station = Project(large.Axis, circle.CenterX, circle.CenterY, circle.CenterZ);
                    if (Math.Abs(station - shoulder) <= GeometryToleranceMm || !IsCompleteCircleEdge(edge) ||
                        !IsOpenHoleMouth(edge, large.RadiusMm)) continue;
                    mouthEdge = edge;
                    mouthCircle = circle;
                    break;
                }
                if (mouthEdge == null || mouthCircle == null) continue;

                holes.Add(new HoleInfo
                {
                    FeatureName = "Geometry-recognized stepped blind hole",
                    HoleWizardType = "Non-counterbore stepped bore (topology verified)",
                    IsStepped = true,
                    IsBlind = true,
                    Diameter = large.RadiusMm * 2.0,
                    Depth = depth,
                    CenterX = mouthCircle.CenterX,
                    CenterY = mouthCircle.CenterY,
                    CenterZ = mouthCircle.CenterZ,
                    AxisDirectionX = large.Axis.Dx,
                    AxisDirectionY = large.Axis.Dy,
                    AxisDirectionZ = large.Axis.Dz,
                    HasCenterLocation = true,
                    TargetEdge = mouthEdge
                });
                large.Info.VerifiedHoleTopology = true;

                // Treat the smaller coaxial passage as its own through hole when
                // it exits the part and opens into the larger stepped cavity.
                Edge smallMouthEdge;
                CircleEdge smallMouthCircle;
                if (TryFindExteriorMouth(small, large.Axis, shoulder,
                    out smallMouthEdge, out smallMouthCircle) &&
                    !small.Info.VerifiedHoleTopology)
                {
                    holes.Add(new HoleInfo
                    {
                        FeatureName = "Geometry-recognized through bore below stepped cavity",
                        HoleWizardType = "Through hole connected to stepped bore (topology verified)",
                        IsThrough = true,
                        Diameter = small.RadiusMm * 2.0,
                        CenterX = smallMouthCircle.CenterX,
                        CenterY = smallMouthCircle.CenterY,
                        CenterZ = smallMouthCircle.CenterZ,
                        AxisDirectionX = small.Axis.Dx,
                        AxisDirectionY = small.Axis.Dy,
                        AxisDirectionZ = small.Axis.Dz,
                        HasCenterLocation = true,
                        TargetEdge = smallMouthEdge
                    });
                    small.Info.VerifiedHoleTopology = true;
                }
            }
        }

        private static bool TryFindExteriorMouth(CylinderFace cylinder, Axis axis,
            double excludedStation, out Edge mouthEdge, out CircleEdge mouthCircle)
        {
            mouthEdge = null;
            mouthCircle = null;
            Array edges = cylinder.Face.GetEdges() as Array;
            if (edges == null) return false;
            foreach (object item in edges)
            {
                Edge edge = item as Edge;
                CircleEdge circle;
                if (edge == null || !TryGetCircleEdge(edge, out circle) ||
                    Math.Abs(circle.RadiusMm - cylinder.RadiusMm) > GeometryToleranceMm ||
                    !AreParallel(circle.AxisX, circle.AxisY, circle.AxisZ, axis.Dx, axis.Dy, axis.Dz) ||
                    !IsCompleteCircleEdge(edge)) continue;
                double station = Project(axis, circle.CenterX, circle.CenterY, circle.CenterZ);
                if (Math.Abs(station - excludedStation) <= GeometryToleranceMm ||
                    !IsOpenHoleMouth(edge, cylinder.RadiusMm)) continue;
                mouthEdge = edge;
                mouthCircle = circle;
                return true;
            }
            return false;
        }

        private static void RecognizeIntersectingThreadHoles(
            List<CylinderFace> cylinders, List<HoleInfo> holes)
        {
            foreach (CylinderFace threadCylinder in cylinders)
            {
                if (threadCylinder.Info.VerifiedHoleTopology || threadCylinder.Info.IsExteriorCylinder) continue;
                double nominalThread = InferMetricThreadDiameter(threadCylinder.RadiusMm * 2.0);
                if (nominalThread <= 0) continue;
                Array edges = threadCylinder.Face.GetEdges() as Array;
                if (edges == null) continue;

                Edge mouthEdge = null;
                CircleEdge mouthCircle = null;
                foreach (object edgeObject in edges)
                {
                    Edge edge = edgeObject as Edge;
                    CircleEdge circle;
                    if (edge == null || !TryGetCircleEdge(edge, out circle) ||
                        Math.Abs(circle.RadiusMm - threadCylinder.RadiusMm) > GeometryToleranceMm ||
                        !AreParallel(circle.AxisX, circle.AxisY, circle.AxisZ,
                            threadCylinder.Axis.Dx, threadCylinder.Axis.Dy, threadCylinder.Axis.Dz) ||
                        !IsCompleteCircleEdge(edge) || !IsOpenHoleMouth(edge, threadCylinder.RadiusMm)) continue;
                    mouthEdge = edge;
                    mouthCircle = circle;
                    break;
                }
                if (mouthEdge == null || mouthCircle == null) continue;

                double terminationDiameter = 0;
                foreach (object edgeObject in edges)
                {
                    Edge edge = edgeObject as Edge;
                    if (edge == null || object.ReferenceEquals(edge, mouthEdge)) continue;
                    foreach (Face2 adjacent in GetAdjacentFaces(edge))
                    {
                        CylinderFace terminatingBore = cylinders.FirstOrDefault(candidate =>
                            candidate.RadiusMm * 2.0 > threadCylinder.RadiusMm * 2.0 + 0.5 &&
                            candidate.Face.IsSame(adjacent));
                        if (terminatingBore == null || !terminatingBore.Face.FaceInSurfaceSense()) continue;
                        double axisDot = Math.Abs(threadCylinder.Axis.Dx * terminatingBore.Axis.Dx +
                            threadCylinder.Axis.Dy * terminatingBore.Axis.Dy +
                            threadCylinder.Axis.Dz * terminatingBore.Axis.Dz);
                        if (axisDot >= 0.999) continue;
                        terminationDiameter = terminatingBore.RadiusMm * 2.0;
                        break;
                    }
                    if (terminationDiameter > 0) break;
                }
                if (terminationDiameter <= 0) continue;

                holes.Add(new HoleInfo
                {
                    FeatureName = "Geometry-recognized threaded hole terminating at bore",
                    HoleWizardType = "Intersecting blind thread (topology verified)",
                    IsBlind = true,
                    IsThreaded = true,
                    Diameter = threadCylinder.RadiusMm * 2.0,
                    ThreadDiameter = nominalThread,
                    ThreadTerminationDiameter = terminationDiameter,
                    CenterX = mouthCircle.CenterX,
                    CenterY = mouthCircle.CenterY,
                    CenterZ = mouthCircle.CenterZ,
                    AxisDirectionX = threadCylinder.Axis.Dx,
                    AxisDirectionY = threadCylinder.Axis.Dy,
                    AxisDirectionZ = threadCylinder.Axis.Dz,
                    HasCenterLocation = true,
                    TargetEdge = mouthEdge
                });
                threadCylinder.Info.VerifiedHoleTopology = true;
            }
        }

        private static bool IsCompleteCircleEdge(Edge edge)
        {
            if (edge == null) return false;
            var trim = edge.GetCurveParams3();
            return trim != null && trim.UMaxValue - trim.UMinValue >= 2 * Math.PI - 0.0001;
        }

        // Nominal diameter and standard coarse pitch in millimetres.
        private static readonly double[,] MetricCoarseProfiles =
        {
            { 1.0, 0.25 }, { 1.2, 0.25 }, { 1.4, 0.30 }, { 1.6, 0.35 }, { 1.8, 0.35 },
            { 2.0, 0.40 }, { 2.2, 0.45 }, { 2.5, 0.45 }, { 3.0, 0.50 }, { 3.5, 0.60 },
            { 4.0, 0.70 }, { 4.5, 0.75 }, { 5.0, 0.80 }, { 6.0, 1.00 }, { 7.0, 1.00 },
            { 8.0, 1.25 }, { 9.0, 1.25 }, { 10.0, 1.50 }
        };

        private static double InferMetricThreadDiameter(double minorDiameterMm)
        {
            const double tolerance = 0.002;
            double match = 0;
            for (int index = 0; index < MetricCoarseProfiles.GetLength(0); index++)
            {
                double nominal = MetricCoarseProfiles[index, 0];
                double pitch = MetricCoarseProfiles[index, 1];
                double basicMinorDiameter = nominal - (5.0 * Math.Sqrt(3.0) / 8.0) * pitch;
                if (Math.Abs(minorDiameterMm - basicMinorDiameter) > tolerance) continue;
                if (match != 0) return 0;
                match = nominal;
            }
            return match;
        }

        private static bool IsOpenHoleMouth(Edge edge, double radiusMm)
        {
            double holeAreaM2 = Math.PI * radiusMm * radiusMm / 1000000.0;
            foreach (Face2 adjacent in GetAdjacentFaces(edge))
            {
                Surface surface = null;
                try
                {
                    surface = adjacent.GetSurface();
                    if (surface == null || !surface.IsPlane()) continue;
                    // The surrounding planar face is larger than the circular bore mouth.
                    // A blind-hole floor is approximately the circle's own area.
                    if (adjacent.GetArea() > holeAreaM2 * 1.20) return true;
                }
                finally
                {
                    ComHelper.SafeRelease(surface);
                }
            }
            return false;
        }

        private static bool IsPlanarHoleBottom(Edge edge, double radiusMm)
        {
            double holeAreaM2 = Math.PI * radiusMm * radiusMm / 1000000.0;
            foreach (Face2 adjacent in GetAdjacentFaces(edge))
            {
                Surface surface = null;
                try
                {
                    surface = adjacent.GetSurface();
                    if (surface == null || !surface.IsPlane()) continue;
                    double faceArea = adjacent.GetArea();
                    if (faceArea >= holeAreaM2 * 0.80 && faceArea <= holeAreaM2 * 1.20)
                        return true;
                }
                finally
                {
                    ComHelper.SafeRelease(surface);
                }
            }
            return false;
        }

        private static bool IsDrillPointBottom(Edge rim, CircleEdge rimCircle)
        {
            foreach (Face2 face in GetAdjacentFaces(rim))
            {
                Surface surface = null;
                try
                {
                    surface = face.GetSurface();
                    if (surface == null || !surface.IsCone() || !face.FaceInSurfaceSense()) continue;

                    double[] cone = surface.ConeParams2 as double[];
                    if (cone == null || cone.Length < 8 ||
                        !AreParallel(cone[3], cone[4], cone[5], rimCircle.AxisX, rimCircle.AxisY, rimCircle.AxisZ))
                        continue;

                    // A drill tip terminates at an apex. A countersink or tapered
                    // continuation has another circular boundary with nonzero radius.
                    Array boundaries = face.GetEdges() as Array;
                    if (boundaries == null) continue;
                    bool closedTip = true;
                    foreach (object item in boundaries)
                    {
                        Edge edge = item as Edge;
                        CircleEdge circle;
                        if (edge == null || !TryGetCircleEdge(edge, out circle)) continue;
                        if (circle.RadiusMm <= GeometryToleranceMm) continue;
                        if (Math.Abs(circle.RadiusMm - rimCircle.RadiusMm) > GeometryToleranceMm ||
                            Math.Abs(circle.CenterX - rimCircle.CenterX) > GeometryToleranceMm ||
                            Math.Abs(circle.CenterY - rimCircle.CenterY) > GeometryToleranceMm ||
                            Math.Abs(circle.CenterZ - rimCircle.CenterZ) > GeometryToleranceMm)
                        {
                            closedTip = false;
                            break;
                        }
                    }
                    if (closedTip) return true;
                }
                finally
                {
                    ComHelper.SafeRelease(surface);
                }
            }
            return false;
        }

        private static void RecognizeCounterbores(
            List<CylinderFace> cylinders, List<HoleInfo> holes)
        {
            for (int i = 0; i < cylinders.Count; i++)
            {
                for (int j = i + 1; j < cylinders.Count; j++)
                {
                    CylinderFace first = cylinders[i];
                    CylinderFace second = cylinders[j];
                    CylinderFace large = first.RadiusMm > second.RadiusMm ? first : second;
                    CylinderFace small = ReferenceEquals(large, first) ? second : first;
                    if (large.Info.VerifiedHoleTopology || small.Info.VerifiedHoleTopology) continue;

                    // Verify the stepped-bore topology for every candidate size.
                    if (large.Info.IsExteriorCylinder || small.Info.IsExteriorCylinder ||
                        !AreCoaxial(large.Axis, small.Axis))
                        continue;

                    double shoulderPosition;
                    Edge targetEdge;
                    if (!TryFindPlanarShoulder(large, small, out shoulderPosition, out targetEdge))
                        continue;

                    double counterboreDepth;
                    if (!TryGetAxialBoundaryDistance(
                        large, shoulderPosition, out counterboreDepth, out int openingSign))
                        continue;

                    if (counterboreDepth <= GeometryToleranceMm) continue;
                    CounterboreStandard nominalStandard = FindStandard(
                        small.RadiusMm * 2.0, large.RadiusMm * 2.0);
                    // For a listed screw size, require the measured shoulder depth to agree with H2.
                    if (nominalStandard == null ||
                        Math.Abs(counterboreDepth - nominalStandard.CounterboreDepthMm) > StandardToleranceMm)
                        continue;

                    HoleInfo hole = new HoleInfo();
                    hole.FeatureName = nominalStandard == null
                        ? "Geometry-recognized counterbore"
                        : "Geometry-recognized " + nominalStandard.Size + " counterbore";
                    hole.HoleWizardType = "Counterbore (topology verified)";
                    hole.IsStepped = true;
                    hole.IsCounterbore = true;
                    hole.IsThrough = HasExteriorBoreMouth(large, large.Axis, shoulderPosition) &&
                        HasExteriorBoreMouth(small, large.Axis, shoulderPosition);
                    hole.Diameter = small.RadiusMm * 2.0;
                    hole.CounterboreDiameter = large.RadiusMm * 2.0;
                    hole.CounterboreDepth = counterboreDepth;
                    double axisAlignment = large.Axis.Dx * small.Axis.Dx +
                        large.Axis.Dy * small.Axis.Dy + large.Axis.Dz * small.Axis.Dz;
                    hole.CounterboreOpeningSign = openingSign * Math.Sign(axisAlignment);
                    hole.CenterX = small.Axis.X;
                    hole.CenterY = small.Axis.Y;
                    hole.CenterZ = small.Axis.Z;
                    hole.AxisDirectionX = small.Axis.Dx;
                    hole.AxisDirectionY = small.Axis.Dy;
                    hole.AxisDirectionZ = small.Axis.Dz;
                    hole.HasCenterLocation = true;
                    hole.TargetEdge = targetEdge;
                    large.Info.VerifiedHoleTopology = true;
                    small.Info.VerifiedHoleTopology = true;
                    holes.Add(hole);
                }
            }
        }

        private static bool HasExteriorBoreMouth(CylinderFace cylinder, Axis referenceAxis, double shoulder)
        {
            Array edges = cylinder.Face.GetEdges() as Array;
            if (edges == null) return false;
            foreach (object item in edges)
            {
                Edge edge = item as Edge;
                CircleEdge circle;
                if (edge == null || !TryGetCircleEdge(edge, out circle) ||
                    Math.Abs(circle.RadiusMm - cylinder.RadiusMm) > GeometryToleranceMm ||
                    !AreParallel(circle.AxisX, circle.AxisY, circle.AxisZ, referenceAxis.Dx, referenceAxis.Dy, referenceAxis.Dz))
                    continue;
                double station = Project(referenceAxis, circle.CenterX, circle.CenterY, circle.CenterZ);
                var trim = edge.GetCurveParams3();
                if (Math.Abs(station - shoulder) > GeometryToleranceMm && trim != null &&
                    trim.UMaxValue - trim.UMinValue >= 2 * Math.PI - 0.0001 &&
                    IsOpenHoleMouth(edge, cylinder.RadiusMm)) return true;
            }
            return false;
        }

        private static CounterboreStandard FindStandard(
            double clearanceDiameterMm, double counterboreDiameterMm)
        {
            foreach (CounterboreStandard standard in CounterboreStandards)
            {
                if (Math.Abs(clearanceDiameterMm - standard.ClearanceDiameterMm) <=
                        StandardToleranceMm &&
                    Math.Abs(counterboreDiameterMm - standard.CounterboreDiameterMm) <=
                        StandardToleranceMm)
                    return standard;
            }
            return null;
        }

        private static bool AreCoaxial(Axis first, Axis second)
        {
            double dot = Math.Abs(first.Dx * second.Dx +
                first.Dy * second.Dy + first.Dz * second.Dz);
            if (dot < 0.99999) return false;

            double dx = second.X - first.X;
            double dy = second.Y - first.Y;
            double dz = second.Z - first.Z;
            double crossX = dy * first.Dz - dz * first.Dy;
            double crossY = dz * first.Dx - dx * first.Dz;
            double crossZ = dx * first.Dy - dy * first.Dx;
            return Math.Sqrt(crossX * crossX + crossY * crossY + crossZ * crossZ) <=
                AxisToleranceMm;
        }

        private static bool TryFindPlanarShoulder(
            CylinderFace large, CylinderFace small, out double shoulderPosition, out Edge targetEdge)
        {
            shoulderPosition = 0;
            targetEdge = null;
            Array largeEdges = large.Face.GetEdges() as Array;
            Array smallEdges = small.Face.GetEdges() as Array;
            if (largeEdges == null || smallEdges == null) return false;

            foreach (object largeEdgeObject in largeEdges)
            {
                Edge largeEdge = largeEdgeObject as Edge;
                CircleEdge largeCircle;
                if (largeEdge == null || !TryGetCircleEdge(largeEdge, out largeCircle) ||
                    Math.Abs(largeCircle.RadiusMm - large.RadiusMm) > GeometryToleranceMm)
                    continue;

                foreach (Face2 largeAdjacent in GetAdjacentFaces(largeEdge))
                {
                    Surface largeAdjacentSurface = null;
                    try
                    {
                        largeAdjacentSurface = largeAdjacent.GetSurface();
                        if (largeAdjacentSurface == null || !largeAdjacentSurface.IsPlane())
                            continue;
                        Array plane = largeAdjacentSurface.PlaneParams as Array;
                        if (plane == null || plane.Length < 6 ||
                            !IsPlaneNormalParallelToAxis(plane, large.Axis))
                            continue;

                        foreach (object smallEdgeObject in smallEdges)
                        {
                            Edge smallEdge = smallEdgeObject as Edge;
                            CircleEdge smallCircle;
                            if (smallEdge == null || !TryGetCircleEdge(smallEdge, out smallCircle) ||
                                Math.Abs(smallCircle.RadiusMm - small.RadiusMm) > GeometryToleranceMm ||
                                Math.Abs(Project(large.Axis, largeCircle.CenterX, largeCircle.CenterY,
                                    largeCircle.CenterZ) - Project(large.Axis, smallCircle.CenterX,
                                    smallCircle.CenterY, smallCircle.CenterZ)) > GeometryToleranceMm)
                                continue;

                            foreach (Face2 smallAdjacent in GetAdjacentFaces(smallEdge))
                            {
                                Surface smallAdjacentSurface = null;
                                try
                                {
                                    smallAdjacentSurface = smallAdjacent.GetSurface();
                                    if (smallAdjacentSurface == null || !smallAdjacentSurface.IsPlane() ||
                                        !largeAdjacent.IsSame(smallAdjacent))
                                        continue;

                                    Array smallPlane = smallAdjacentSurface.PlaneParams as Array;
                                    if (smallPlane == null || smallPlane.Length < 6 ||
                                        !IsPlaneNormalParallelToAxis(smallPlane, large.Axis))
                                        continue;

                                    shoulderPosition = Project(large.Axis, largeCircle.CenterX,
                                        largeCircle.CenterY, largeCircle.CenterZ);
                                    targetEdge = smallEdge;
                                    return true;
                                }
                                finally
                                {
                                    ComHelper.SafeRelease(smallAdjacentSurface);
                                }
                            }
                        }
                    }
                    finally
                    {
                        ComHelper.SafeRelease(largeAdjacentSurface);
                    }
                }
            }
            return false;
        }

        private static bool TryGetAxialExtent(CylinderFace cylinder, out double start, out double end)
        {
            start = 0;
            end = 0;
            Array edges = cylinder.Face.GetEdges() as Array;
            if (edges == null) return false;
            double min = double.MaxValue;
            double max = double.MinValue;
            int boundaryCount = 0;
            foreach (object edgeObject in edges)
            {
                Edge edge = edgeObject as Edge;
                CircleEdge circle;
                if (edge == null || !TryGetCircleEdge(edge, out circle) ||
                    Math.Abs(circle.RadiusMm - cylinder.RadiusMm) > GeometryToleranceMm ||
                    !AreParallel(circle.AxisX, circle.AxisY, circle.AxisZ,
                        cylinder.Axis.Dx, cylinder.Axis.Dy, cylinder.Axis.Dz))
                    continue;
                double station = Project(cylinder.Axis, circle.CenterX, circle.CenterY, circle.CenterZ);
                if (station < min) min = station;
                if (station > max) max = station;
                boundaryCount++;
            }
            if (boundaryCount < 2 || max - min <= GeometryToleranceMm) return false;
            start = min;
            end = max;
            return true;
        }
        private static bool TryGetAxialBoundaryDistance(
            CylinderFace cylinder, double shoulderPosition, out double depthMm, out int openingSign)
        {
            depthMm = 0;
            openingSign = 0;
            Array edges = cylinder.Face.GetEdges() as Array;
            if (edges == null) return false;

            double nearestOtherBoundary = double.MaxValue;
            foreach (object edgeObject in edges)
            {
                Edge edge = edgeObject as Edge;
                CircleEdge circle;
                if (edge == null || !TryGetCircleEdge(edge, out circle) ||
                    Math.Abs(circle.RadiusMm - cylinder.RadiusMm) > GeometryToleranceMm ||
                    !AreParallel(circle.AxisX, circle.AxisY, circle.AxisZ,
                        cylinder.Axis.Dx, cylinder.Axis.Dy, cylinder.Axis.Dz))
                    continue;

                double position = Project(cylinder.Axis, circle.CenterX,
                    circle.CenterY, circle.CenterZ);
                double distance = Math.Abs(position - shoulderPosition);
                if (distance > GeometryToleranceMm && distance < nearestOtherBoundary)
                {
                    nearestOtherBoundary = distance;
                    openingSign = Math.Sign(position - shoulderPosition);
                }
            }

            if (nearestOtherBoundary == double.MaxValue) return false;
            depthMm = nearestOtherBoundary;
            return true;
        }

        private static List<Face2> GetAdjacentFaces(Edge edge)
        {
            List<Face2> result = new List<Face2>();
            Array faces = edge.GetTwoAdjacentFaces2() as Array;
            if (faces == null) return result;
            foreach (object faceObject in faces)
            {
                Face2 face = faceObject as Face2;
                if (face != null) result.Add(face);
            }
            return result;
        }

        private static bool TryGetCircleEdge(Edge edge, out CircleEdge circle)
        {
            circle = null;
            Curve curve = null;
            try
            {
                curve = edge.GetCurve();
                if (curve == null || !curve.IsCircle()) return false;
                Array parameters = curve.CircleParams as Array;
                if (parameters == null || parameters.Length < 7) return false;
                circle = new CircleEdge();
                circle.CenterX = Convert.ToDouble(parameters.GetValue(0)) * MeterToMm;
                circle.CenterY = Convert.ToDouble(parameters.GetValue(1)) * MeterToMm;
                circle.CenterZ = Convert.ToDouble(parameters.GetValue(2)) * MeterToMm;
                circle.AxisX = Convert.ToDouble(parameters.GetValue(3));
                circle.AxisY = Convert.ToDouble(parameters.GetValue(4));
                circle.AxisZ = Convert.ToDouble(parameters.GetValue(5));
                circle.RadiusMm = Convert.ToDouble(parameters.GetValue(6)) * MeterToMm;
                return true;
            }
            finally
            {
                ComHelper.SafeRelease(curve);
            }
        }

        private static bool IsPlaneNormalParallelToAxis(Array plane, Axis axis)
        {
            return AreParallel(
                Convert.ToDouble(plane.GetValue(0)),
                Convert.ToDouble(plane.GetValue(1)),
                Convert.ToDouble(plane.GetValue(2)),
                axis.Dx, axis.Dy, axis.Dz);
        }

        private static bool AreParallel(
            double ax, double ay, double az, double bx, double by, double bz)
        {
            double aLength = Math.Sqrt(ax * ax + ay * ay + az * az);
            double bLength = Math.Sqrt(bx * bx + by * by + bz * bz);
            if (aLength == 0 || bLength == 0) return false;
            double dot = Math.Abs((ax * bx + ay * by + az * bz) /
                (aLength * bLength));
            return dot >= 0.9999;
        }

        private static double Project(Axis axis, double x, double y, double z)
        {
            return (x - axis.X) * axis.Dx +
                (y - axis.Y) * axis.Dy +
                (z - axis.Z) * axis.Dz;
        }

        private sealed class CounterboreStandard
        {
            public readonly string Size;
            public readonly double ClearanceDiameterMm;
            public readonly double CounterboreDiameterMm;
            public readonly double CounterboreDepthMm;

            public CounterboreStandard(string size, double clearanceDiameterMm,
                double counterboreDiameterMm, double counterboreDepthMm)
            {
                Size = size;
                ClearanceDiameterMm = clearanceDiameterMm;
                CounterboreDiameterMm = counterboreDiameterMm;
                CounterboreDepthMm = counterboreDepthMm;
            }
        }

        private sealed class CylinderFace
        {
            public readonly Face2 Face;
            public readonly Axis Axis;
            public readonly double RadiusMm;
            public CylinderInfo Info;

            public CylinderFace(Face2 face, Axis axis, double radiusMm)
            { Face = face; Axis = axis; RadiusMm = radiusMm; }
        }

        private sealed class Axis
        {
            public readonly double X, Y, Z, Dx, Dy, Dz;
            public Axis(double x, double y, double z, double dx, double dy, double dz)
            {
                X = x; Y = y; Z = z;
                double length = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                Dx = length == 0 ? 0 : dx / length;
                Dy = length == 0 ? 0 : dy / length;
                Dz = length == 0 ? 0 : dz / length;
            }
        }

        private sealed class CircleEdge
        {
            public double CenterX, CenterY, CenterZ;
            public double AxisX, AxisY, AxisZ;
            public double RadiusMm;
        }
    }
}





