using System;
using System.Collections.Generic;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using UAD.Geometry.Models;

namespace UAD.Geometry.Features
{
    /// <summary>Recognizes native Chamfer features and rotational 45-degree chamfers on imported solids.</summary>
    public class ChamferAnalyzer
    {
        private const double MeterToMm = 1000.0;
        private const double AngleToleranceDegrees = 0.5;
        private const double SizeToleranceMm = 0.02;

        public void Analyze(ModelDoc2 model, GeometryInfo info)
        {
            if (model == null) throw new ArgumentNullException(nameof(model));
            if (info == null) throw new ArgumentNullException(nameof(info));
            info.Chamfers.Clear();

            AnalyzeFeatureTree(model, info.Chamfers);
            // Neutral CAD imports often have no Chamfer feature history. For those,
            // infer only rotational chamfers from conical faces bounded by coaxial
            // circular edges; do not label every cone as a chamfer.
            if (info.Chamfers.Count == 0) AnalyzeConicalFaces(model, info.Chamfers);
        }

        private static void AnalyzeFeatureTree(ModelDoc2 model, List<ChamferInfo> result)
        {
            Feature feature = model.FirstFeature() as Feature;
            while (feature != null)
            {
                Feature next = null;
                ChamferFeatureData2 data = null;
                try
                {
                    next = feature.GetNextFeature() as Feature;
                    if (string.Equals(feature.GetTypeName2(), "Chamfer", StringComparison.OrdinalIgnoreCase))
                    {
                        data = feature.GetDefinition() as ChamferFeatureData2;
                        if (data != null) AddNativeChamfer(model, feature.Name, data, result);
                    }
                }
                catch
                {
                    // Some imported/history nodes do not expose feature definitions.
                }
                finally
                {
                    ComHelper.SafeRelease(data, feature);
                }
                feature = next;
            }
        }

        private static void AddNativeChamfer(ModelDoc2 model, string name, ChamferFeatureData2 data, List<ChamferInfo> result)
        {
            bool accessed = false;
            try
            {
                accessed = data.AccessSelections(model, null);
                object[] edges = data.Edges as object[] ?? new object[0];
                if (edges.Length == 0) return;

                double firstDistance = SafeDistance(data, 0);
                if (firstDistance <= 0) return;
                double secondDistance = data.EqualDistance ? firstDistance : SafeDistance(data, 1);
                int type = data.Type;
                double angleDegrees;
                if (type == 1) angleDegrees = Math.Abs(data.EdgeChamferAngle) * 180.0 / Math.PI;
                else if (type == 2 && secondDistance > 0)
                    angleDegrees = Math.Atan2(secondDistance, firstDistance) * 180.0 / Math.PI;
                else angleDegrees = 45.0;

                result.Add(new ChamferInfo
                {
                    FeatureName = name,
                    SizeMm = firstDistance * MeterToMm,
                    SecondSizeMm = secondDistance * MeterToMm,
                    AngleDegrees = angleDegrees,
                    EdgeCount = edges.Length,
                    IsAround = edges.All(IsCircularEdge),
                    TargetEdges = edges
                });
            }
            finally
            {
                if (accessed)
                {
                    try { data.ReleaseSelectionAccess(); } catch { }
                }
            }
        }

        private static double SafeDistance(ChamferFeatureData2 data, int index)
        {
            try { return Math.Abs(data.GetEdgeChamferDistance(index)); }
            catch { return 0; }
        }

        private static bool IsCircularEdge(object edgeObject)
        {
            Edge edge = edgeObject as Edge;
            Curve curve = null;
            try
            {
                curve = edge == null ? null : edge.GetCurve();
                return curve != null && curve.IsCircle();
            }
            finally
            {
                ComHelper.SafeRelease(curve);
            }
        }

        private static void AnalyzeConicalFaces(ModelDoc2 model, List<ChamferInfo> result)
        {
            PartDoc part = model as PartDoc;
            Array bodies = part == null ? null : part.GetBodies2((int)swBodyType_e.swSolidBody, true) as Array;
            if (bodies == null) return;

            foreach (object bodyObject in bodies)
            {
                try
                {
                    Body2 body = bodyObject as Body2;
                    Array faces = body == null ? null : body.GetFaces() as Array;
                    if (faces == null) continue;

                    foreach (object faceObject in faces)
                    {
                        Surface surface = null;
                        try
                        {
                            Face2 face = faceObject as Face2;
                            surface = face == null ? null : face.GetSurface();
                            if (surface == null || !surface.IsCone()) continue;
                            Array cone = surface.ConeParams as Array;
                            if (cone == null || cone.Length < 8) continue;

                            double halfAngle = Math.Abs(Convert.ToDouble(cone.GetValue(7))) * 180.0 / Math.PI;
                            double includedChamferAngle = Math.Min(halfAngle, 90.0 - halfAngle);
                            if (Math.Abs(includedChamferAngle - 45.0) > AngleToleranceDegrees) continue;

                            Array edges = face.GetEdges() as Array;
                            if (edges == null) continue;
                            var circles = new List<Tuple<Edge, double>>();
                            foreach (object edgeObject in edges)
                            {
                                Curve curve = null;
                                try
                                {
                                    Edge edge = edgeObject as Edge;
                                    curve = edge == null ? null : edge.GetCurve();
                                    Array circle = curve == null || !curve.IsCircle() ? null : curve.CircleParams as Array;
                                    if (circle != null && circle.Length >= 7)
                                        circles.Add(Tuple.Create(edge, Math.Abs(Convert.ToDouble(circle.GetValue(6)) * MeterToMm)));
                                }
                                finally
                                {
                                    ComHelper.SafeRelease(curve);
                                }
                            }
                            if (circles.Count < 2) continue;
                            double minRadius = circles.Min(c => c.Item2);
                            double maxRadius = circles.Max(c => c.Item2);
                            double chamferSize = maxRadius - minRadius;
                            if (chamferSize <= SizeToleranceMm) continue;

                            // Use the largest circular boundary as the arrow target. A full
                            // circular cone face describes a chamfer all around its axis.
                            Edge target = circles.First(c => Math.Abs(c.Item2 - maxRadius) <= SizeToleranceMm).Item1;
                            result.Add(new ChamferInfo
                            {
                                FeatureName = "Conical chamfer face",
                                SizeMm = chamferSize,
                                SecondSizeMm = chamferSize,
                                AngleDegrees = 45.0,
                                EdgeCount = 1,
                                IsAround = true,
                                TargetEdges = new object[] { target }
                            });
                        }
                        finally
                        {
                            ComHelper.SafeRelease(surface, faceObject);
                        }
                    }
                }
                finally
                {
                    ComHelper.SafeRelease(bodyObject);
                }
            }
        }
    }
}
