using System;
using System.Collections.Generic;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using UAD.Geometry.Models;

namespace UAD.Geometry.Features
{
    /// <summary>Recognizes obround slots from their planar opening loop and end-arc topology.</summary>
    public sealed class SlotAnalyzer
    {
        private const double MeterToMm = 1000.0;
        private const double RadiusToleranceMm = 0.05;
        private const double PointToleranceMm = 0.15;
        private const double MinimumThroughSeparationMm = 0.25;

        private sealed class SlotProfile
        {
            public double RadiusMm;
            public double CenterDistanceMm;
            public double[] Arc1;
            public double[] Arc2;
            public double[] Normal;
            public double StationMm;
            public Edge[] ArcEdges;
        }

        public void Analyze(ModelDoc2 model, GeometryInfo geometry)
        {
            if (model == null) throw new ArgumentNullException("model");
            if (geometry == null) throw new ArgumentNullException("geometry");
            if (geometry.Slots == null) geometry.Slots = new List<SlotInfo>();
            geometry.Slots.Clear();
            if (model.GetType() != (int)swDocumentTypes_e.swDocPART) return;

            PartDoc part = model as PartDoc;
            Array bodies = part == null ? null : part.GetBodies2((int)swBodyType_e.swSolidBody, true) as Array;
            if (bodies == null) return;
            var profiles = new List<SlotProfile>();
            foreach (Body2 body in bodies.OfType<Body2>())
            {
                try
                {
                    Array faces = body.GetFaces() as Array;
                    if (faces == null) continue;
                    foreach (Face2 face in faces.OfType<Face2>())
                    {
                        Surface surface = null;
                        try
                        {
                            surface = face.GetSurface() as Surface;
                            if (surface == null || !surface.IsPlane()) continue;
                            Array plane = surface.PlaneParams as Array;
                            if (plane == null || plane.Length < 6) continue;
                            double[] normal = Normalize(new[]
                            {
                                ToDouble(plane, 0), ToDouble(plane, 1), ToDouble(plane, 2)
                            });
                            if (normal == null) continue;
                            double[] planePoint = new[]
                            {
                                ToDouble(plane, 3) * MeterToMm,
                                ToDouble(plane, 4) * MeterToMm,
                                ToDouble(plane, 5) * MeterToMm
                            };
                            double station = Dot(planePoint, normal);
                            Array loops = face.GetLoops() as Array;
                            if (loops == null) continue;
                            foreach (ILoop2 loop in loops.OfType<ILoop2>())
                            {
                                try
                                {
                                    if (loop.IsOuter() || loop.GetEdgeCount() != 4) continue;
                                    SlotProfile profile;
                                    if (TryReadObround(loop, normal, station, out profile)) profiles.Add(profile);
                                }
                                finally
                                {
                                    ComHelper.SafeRelease(loop);
                                }
                            }
                        }
                        finally
                        {
                            ComHelper.SafeRelease(surface, face);
                        }
                    }
                }
                finally
                {
                    ComHelper.SafeRelease(body);
                }
            }

            foreach (SlotProfile profile in profiles)
            {
                SlotInfo slot = geometry.Slots.FirstOrDefault(existing => SameProjectedProfile(existing, profile));
                if (slot == null)
                {
                    slot = new SlotInfo
                    {
                        RadiusMm = profile.RadiusMm,
                        CenterDistanceMm = profile.CenterDistanceMm,
                        OverallLengthMm = profile.CenterDistanceMm + 2.0 * profile.RadiusMm,
                        CenterX = (profile.Arc1[0] + profile.Arc2[0]) / 2.0,
                        CenterY = (profile.Arc1[1] + profile.Arc2[1]) / 2.0,
                        CenterZ = (profile.Arc1[2] + profile.Arc2[2]) / 2.0,
                        Arc1X = profile.Arc1[0], Arc1Y = profile.Arc1[1], Arc1Z = profile.Arc1[2],
                        Arc2X = profile.Arc2[0], Arc2Y = profile.Arc2[1], Arc2Z = profile.Arc2[2],
                        AxisDirectionX = profile.Normal[0],
                        AxisDirectionY = profile.Normal[1],
                        AxisDirectionZ = profile.Normal[2]
                    };
                    geometry.Slots.Add(slot);
                }
                else
                {
                    double[] currentCenter = { slot.CenterX, slot.CenterY, slot.CenterZ };
                    double[] candidateCenter = Scale(Add(profile.Arc1, profile.Arc2), 0.5);
                    double[] slotNormal = { slot.AxisDirectionX, slot.AxisDirectionY, slot.AxisDirectionZ };
                    double separation = Math.Abs(Dot(Subtract(candidateCenter, currentCenter), slotNormal));
                    if (separation >= MinimumThroughSeparationMm)
                    {
                        slot.IsThrough = true;
                        slot.DepthMm = separation;
                    }
                }

                foreach (Edge edge in profile.ArcEdges)
                    if (!slot.TargetEdges.Any(existing => object.Equals(existing, edge))) slot.TargetEdges.Add(edge);
            }
        }

        private static bool TryReadObround(ILoop2 loop, double[] normal, double station, out SlotProfile profile)
        {
            profile = null;
            Array edgeArray = loop.GetEdges() as Array;
            if (edgeArray == null || edgeArray.Length != 4) return false;
            var lines = new List<Tuple<Edge, double[], double[]>>();
            var arcs = new List<Tuple<Edge, double[], double, double[]>>();
            foreach (Edge edge in edgeArray.OfType<Edge>())
            {
                Curve curve = null;
                CurveParamData trim = null;
                try
                {
                    curve = edge.GetCurve() as Curve;
                    if (curve == null) return false;
                    if (curve.IsLine())
                    {
                        double[] first, second;
                        if (!GetEndpoints(edge, out first, out second)) return false;
                        lines.Add(Tuple.Create(edge, first, second));
                    }
                    else if (curve.IsCircle())
                    {
                        Array circle = curve.CircleParams as Array;
                        if (circle == null || circle.Length < 7) return false;
                        double[] circleAxis = Normalize(new[]
                        {
                            ToDouble(circle, 3), ToDouble(circle, 4), ToDouble(circle, 5)
                        });
                        if (circleAxis == null || Math.Abs(Dot(circleAxis, normal)) < 0.999) return false;
                        trim = edge.GetCurveParams3();
                        if (trim == null || Math.Abs(Math.Abs(trim.UMaxValue - trim.UMinValue) - Math.PI) > 0.08)
                            return false;
                        arcs.Add(Tuple.Create(edge, new[]
                        {
                            ToDouble(circle, 0) * MeterToMm,
                            ToDouble(circle, 1) * MeterToMm,
                            ToDouble(circle, 2) * MeterToMm
                        }, ToDouble(circle, 6) * MeterToMm, circleAxis));
                    }
                    else return false;
                }
                finally
                {
                    ComHelper.SafeRelease(trim, curve);
                }
            }
            if (lines.Count != 2 || arcs.Count != 2 ||
                Math.Abs(arcs[0].Item3 - arcs[1].Item3) > RadiusToleranceMm) return false;

            double[] firstCenter = arcs[0].Item2;
            double[] secondCenter = arcs[1].Item2;
            double[] centerVector = Subtract(secondCenter, firstCenter);
            double centerDistance = Length(centerVector);
            if (centerDistance <= PointToleranceMm) return false;
            double[] centerDirection = Scale(centerVector, 1.0 / centerDistance);
            foreach (var line in lines)
            {
                double[] lineVector = Subtract(line.Item3, line.Item2);
                double lineLength = Length(lineVector);
                if (lineLength <= 0 || Math.Abs(lineLength - centerDistance) > PointToleranceMm) return false;
                if (Math.Abs(Dot(Scale(lineVector, 1.0 / lineLength), centerDirection)) < 0.995) return false;
                if (!EndpointOnArc(line.Item2, firstCenter, secondCenter, arcs[0].Item3) ||
                    !EndpointOnArc(line.Item3, firstCenter, secondCenter, arcs[0].Item3)) return false;
            }

            // Canonical ordering keeps profiles from opposite faces comparable.
            if (ComparePoint(firstCenter, secondCenter) > 0)
            {
                double[] swap = firstCenter; firstCenter = secondCenter; secondCenter = swap;
            }
            profile = new SlotProfile
            {
                RadiusMm = (arcs[0].Item3 + arcs[1].Item3) / 2.0,
                CenterDistanceMm = centerDistance,
                Arc1 = firstCenter,
                Arc2 = secondCenter,
                Normal = normal,
                StationMm = station,
                ArcEdges = arcs.Select(arc => arc.Item1).ToArray()
            };
            return true;
        }

        private static bool SameProjectedProfile(SlotInfo existing, SlotProfile candidate)
        {
            double[] normal = { existing.AxisDirectionX, existing.AxisDirectionY, existing.AxisDirectionZ };
            if (Math.Abs(Dot(normal, candidate.Normal)) < 0.999 ||
                Math.Abs(existing.RadiusMm - candidate.RadiusMm) > RadiusToleranceMm ||
                Math.Abs(existing.CenterDistanceMm - candidate.CenterDistanceMm) > PointToleranceMm)
                return false;
            double[] first = { existing.Arc1X, existing.Arc1Y, existing.Arc1Z };
            double[] second = { existing.Arc2X, existing.Arc2Y, existing.Arc2Z };
            return ProjectedDistance(first, candidate.Arc1, normal) <= PointToleranceMm &&
                    ProjectedDistance(second, candidate.Arc2, normal) <= PointToleranceMm ||
                ProjectedDistance(first, candidate.Arc2, normal) <= PointToleranceMm &&
                    ProjectedDistance(second, candidate.Arc1, normal) <= PointToleranceMm;
        }

        private static double ProjectedDistance(double[] first, double[] second, double[] normal)
        {
            double[] delta = Subtract(second, first);
            double axial = Dot(delta, normal);
            return Length(Subtract(delta, Scale(normal, axial)));
        }

        private static bool EndpointOnArc(double[] point, double[] first, double[] second, double radius)
        {
            return Math.Abs(Length(Subtract(point, first)) - radius) <= PointToleranceMm ||
                Math.Abs(Length(Subtract(point, second)) - radius) <= PointToleranceMm;
        }

        private static bool GetEndpoints(Edge edge, out double[] first, out double[] second)
        {
            first = second = null;
            Vertex start = null;
            Vertex end = null;
            try
            {
                start = edge.GetStartVertex() as Vertex;
                end = edge.GetEndVertex() as Vertex;
                if (start == null || end == null) return false;
                first = ReadPoint(start.GetPoint() as Array);
                second = ReadPoint(end.GetPoint() as Array);
                return first != null && second != null;
            }
            finally
            {
                ComHelper.SafeRelease(start, end);
            }
        }

        private static double[] ReadPoint(Array point)
        {
            if (point == null || point.Length < 3) return null;
            return new[] { ToDouble(point, 0) * MeterToMm, ToDouble(point, 1) * MeterToMm, ToDouble(point, 2) * MeterToMm };
        }

        private static int ComparePoint(double[] first, double[] second)
        {
            for (int axis = 0; axis < 3; axis++)
            {
                int comparison = first[axis].CompareTo(second[axis]);
                if (comparison != 0) return comparison;
            }
            return 0;
        }

        private static double ToDouble(Array values, int index)
        {
            return Convert.ToDouble(values.GetValue(index), System.Globalization.CultureInfo.InvariantCulture);
        }

        private static double[] Normalize(double[] vector)
        {
            double length = Length(vector);
            return length <= 1e-12 ? null : Scale(vector, 1.0 / length);
        }

        private static double[] Subtract(double[] first, double[] second)
        {
            return new[] { first[0] - second[0], first[1] - second[1], first[2] - second[2] };
        }

        private static double[] Add(double[] first, double[] second)
        {
            return new[] { first[0] + second[0], first[1] + second[1], first[2] + second[2] };
        }

        private static double[] Scale(double[] vector, double factor)
        {
            return new[] { vector[0] * factor, vector[1] * factor, vector[2] * factor };
        }

        private static double Dot(double[] first, double[] second)
        {
            return first[0] * second[0] + first[1] * second[1] + first[2] * second[2];
        }

        private static double Length(double[] vector)
        {
            return Math.Sqrt(Dot(vector, vector));
        }
    }
}
