using System;
using System.Collections.Generic;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using UAD.Geometry.Models;

namespace UAD.Geometry.Features
{
    /// <summary>Reads native simple fillets and reports imported toroidal faces as unverified candidates.</summary>
    public class FilletAnalyzer
    {
        private const double MeterToMm = 1000.0;
        private const double MinimumRadiusMm = 0.001;

        public void Analyze(ModelDoc2 model, GeometryInfo info)
        {
            if (model == null) throw new ArgumentNullException(nameof(model));
            if (info == null) throw new ArgumentNullException(nameof(info));
            info.Fillets.Clear();
            AnalyzeNativeFeatures(model, info.Fillets);
            // Read the final solid topology as well as feature history. STEP imports
            // have no Fillet feature node, and pocket-corner blends are commonly
            // cylindrical faces rather than toroidal faces.
            AnalyzeCurvedBlendFaces(model, info.Fillets);
            if (info.Fillets.Count == 0) AnalyzeToroidalFaces(model, info.Fillets);
        }

        private static void AnalyzeCurvedBlendFaces(ModelDoc2 model, List<FilletInfo> result)
        {
            if (model.GetType() != (int)swDocumentTypes_e.swDocPART) return;
            PartDoc part = model as PartDoc;
            Array bodies = part == null ? null : part.GetBodies2((int)swBodyType_e.swSolidBody, true) as Array;
            if (bodies == null) return;
            // Cache planar face normals per body so large shared walls are not re-queried via COM
            // for every cylindrical/toroidal face.
            var planeCache = new Dictionary<Face2, double[]>();
            foreach (Body2 body in bodies)
            {
                try
                {
                    Array faces = body.GetFaces() as Array;
                    if (faces == null) continue;
                    foreach (Face2 face in faces)
                    {
                        Surface surface = null;
                        try
                        {
                            surface = face.GetSurface() as Surface;
                            if (surface == null) continue;
                            double radiusMm;
                            Array cylinderAxis = null;
                            if (surface.IsCylinder())
                            {
                                Array parameters = surface.CylinderParams as Array;
                                if (parameters == null || parameters.Length < 7) continue;
                                cylinderAxis = parameters;
                                radiusMm = Math.Abs(Convert.ToDouble(parameters.GetValue(6))) * MeterToMm;
                            }
                            else if (surface.IsTorus())
                            {
                                Array parameters = surface.TorusParams as Array;
                                if (parameters == null || parameters.Length < 8) continue;
                                radiusMm = Math.Abs(Convert.ToDouble(parameters.GetValue(7))) * MeterToMm;
                            }
                            else continue;

                            if (radiusMm < MinimumRadiusMm || !HasTwoPrincipalPlanarNeighbors(face, cylinderAxis, planeCache)) continue;
                            Array edges = face.GetEdges() as Array;
                            var radiusEdges = new List<object>();
                            if (edges != null)
                            {
                                foreach (Edge edge in edges)
                                {
                                    Curve curve = null;
                                    try
                                    {
                                        curve = edge.GetCurve() as Curve;
                                        if (curve == null || !curve.IsCircle()) continue;
                                        Array circle = curve.CircleParams as Array;
                                        if (circle == null || circle.Length < 7) continue;
                                        double edgeRadius = Math.Abs(Convert.ToDouble(circle.GetValue(6))) * MeterToMm;
                                        if (Math.Abs(edgeRadius - radiusMm) <= 0.05) radiusEdges.Add(edge);
                                    }
                                    finally
                                    {
                                        ComHelper.SafeRelease(curve);
                                    }
                                }
                            }
                            if (radiusEdges.Count == 0) continue;

                            // One blend face is one counted blend; its two boundary arcs
                            // must not inflate the quantity to two.
                            bool duplicate = result.Any(existing => existing != null &&
                                Math.Abs(existing.RadiusMm - radiusMm) <= 0.05 &&
                                existing.TargetEdges != null &&
                                existing.TargetEdges.Any(oldEdge => radiusEdges.Any(edge => object.Equals(edge, oldEdge))));
                            if (duplicate) continue;
                            result.Add(new FilletInfo
                            {
                                FeatureName = "Curved pocket blend",
                                RadiusMm = radiusMm,
                                EdgeCount = 1,
                                IsNativeFeature = false,
                                TargetEdges = radiusEdges.ToArray()
                            });
                        }
                        finally
                        {
                            ComHelper.SafeRelease(surface);
                        }
                    }
                }
                finally
                {
                    ComHelper.SafeRelease(body);
                }
            }
        }

        private static bool HasTwoPrincipalPlanarNeighbors(Face2 face, Array cylinderAxis, Dictionary<Face2, double[]> planeCache)
        {
            int firstAxis = -1;
            Array edges = face.GetEdges() as Array;
            if (edges == null) return false;
            double ax = cylinderAxis != null ? Convert.ToDouble(cylinderAxis.GetValue(3)) : 0;
            double ay = cylinderAxis != null ? Convert.ToDouble(cylinderAxis.GetValue(4)) : 0;
            double az = cylinderAxis != null ? Convert.ToDouble(cylinderAxis.GetValue(5)) : 0;
            foreach (Edge edge in edges)
            {
                Array adjacent = edge.GetTwoAdjacentFaces2() as Array;
                if (adjacent == null) continue;
                foreach (Face2 neighbor in adjacent)
                {
                    if (neighbor == null || object.Equals(face, neighbor)) continue;
                    double[] plane;
                    if (!planeCache.TryGetValue(neighbor, out plane))
                    {
                        Surface surface = null;
                        try
                        {
                            surface = neighbor.GetSurface() as Surface;
                            Array rawPlane = surface == null || !surface.IsPlane() ? null : surface.PlaneParams as Array;
                            if (rawPlane != null && rawPlane.Length >= 3)
                            {
                                plane = new[]
                                {
                                    Convert.ToDouble(rawPlane.GetValue(0)),
                                    Convert.ToDouble(rawPlane.GetValue(1)),
                                    Convert.ToDouble(rawPlane.GetValue(2))
                                };
                            }
                            else plane = null;
                        }
                        finally
                        {
                            ComHelper.SafeRelease(surface);
                        }
                        planeCache[neighbor] = plane;
                    }
                    if (plane == null) continue;
                    if (cylinderAxis != null && Math.Abs(plane[0] * ax + plane[1] * ay + plane[2] * az) > 0.015) continue;
                    double nx = Math.Abs(plane[0]), ny = Math.Abs(plane[1]), nz = Math.Abs(plane[2]);
                    int axis = nx >= ny && nx >= nz ? 0 : ny >= nz ? 1 : 2;
                    double primary = axis == 0 ? nx : axis == 1 ? ny : nz;
                    if (primary < 0.985) continue;
                    if ((axis != 0 && nx > 0.15) || (axis != 1 && ny > 0.15) || (axis != 2 && nz > 0.15)) continue;
                    if (firstAxis >= 0 && firstAxis != axis) return true;
                    firstAxis = axis;
                }
            }
            return false;
        }

        private static void AnalyzeNativeFeatures(ModelDoc2 model, List<FilletInfo> result)
        {
            Feature current = model.FirstFeature() as Feature;
            while (current != null)
            {
                Feature next = null;
                SimpleFilletFeatureData2 definition = null;
                try { next = current.GetNextFeature() as Feature; } catch { }
                try
                {
                    if (string.Equals(current.GetTypeName2(), "Fillet", StringComparison.OrdinalIgnoreCase))
                    {
                        definition = current.GetDefinition() as SimpleFilletFeatureData2;
                        if (definition != null)
                        {
                            bool accessed = false;
                            try
                            {
                                accessed = definition.AccessSelections(model, null);
                                double radius = Math.Abs(definition.DefaultRadius) * MeterToMm;
                                if (radius >= MinimumRadiusMm)
                                {
                                    object[] edges = definition.Edges as object[] ?? new object[0];
                                    result.Add(new FilletInfo
                                    {
                                        FeatureName = current.Name,
                                        RadiusMm = radius,
                                        EdgeCount = Math.Max(1, edges.Length),
                                        IsNativeFeature = true,
                                        TargetEdges = edges
                                    });
                                }
                            }
                            finally
                            {
                                if (accessed) { try { definition.ReleaseSelectionAccess(); } catch { } }
                            }
                        }
                    }
                }
                catch
                {
                    // Skip suppressed or unsupported history nodes and continue scanning.
                }
                finally
                {
                    ComHelper.SafeRelease(definition, current);
                }
                current = next;
            }
        }

        private static void AnalyzeToroidalFaces(ModelDoc2 model, List<FilletInfo> result)
        {
            if (model.GetType() != (int)swDocumentTypes_e.swDocPART) return;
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
                            if (surface == null || !surface.IsTorus()) continue;
                            Array torus = surface.TorusParams as Array;
                            if (torus == null || torus.Length < 8) continue;
                            double radiusMm = Math.Abs(Convert.ToDouble(torus.GetValue(7))) * MeterToMm;
                            if (radiusMm < MinimumRadiusMm) continue;
                            Array edges = face.GetEdges() as Array;
                            result.Add(new FilletInfo
                            {
                                FeatureName = "Toroidal face candidate",
                                RadiusMm = radiusMm,
                                EdgeCount = edges == null ? 1 : Math.Max(1, edges.Length),
                                IsNativeFeature = false,
                                TargetEdges = edges == null ? new object[0] : ToObjectArray(edges)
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

        private static object[] ToObjectArray(Array array)
        {
            var values = new List<object>();
            foreach (object item in array) values.Add(item);
            return values.ToArray();
        }
    }
}
