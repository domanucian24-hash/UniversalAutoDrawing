using System;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using UAD.Geometry.Models;

namespace UAD.Geometry.Edges
{
    public class EdgeAnalyzer
    {
        private const double METER_TO_MM = 1000.0;

        public void Analyze(ModelDoc2 model, GeometryInfo info)
        {
            if (model == null)
            {
                throw new ArgumentNullException("model");
            }

            if (info == null)
            {
                throw new ArgumentNullException("info");
            }

            if (model.GetType() !=
                (int)swDocumentTypes_e.swDocPART)
            {
                throw new InvalidOperationException(
                    "Document must be a SolidWorks Part.");
            }

            // RESET DATA
            info.EdgeCount = 0;
            info.VertexCount = 0;

            info.LineEdgeCount = 0;
            info.CircleEdgeCount = 0;
            info.EllipseEdgeCount = 0;
            info.OtherEdgeCount = 0;

            info.TotalEdgeLength = 0;

            // GET PART
            PartDoc part = (PartDoc)model;

            // GET SOLID BODIES
            object bodiesObject = part.GetBodies2(
                (int)swBodyType_e.swSolidBody,
                true);

            Array bodies = bodiesObject as Array;

            if (bodies == null)
            {
                return;
            }

            foreach (object bodyObject in bodies)
            {
                try
                {
                    Body2 body = bodyObject as Body2;

                    if (body == null)
                        continue;

                    // =================================
                    // 1. ANALYZE VERTICES
                    // =================================

                    object verticesObject = body.GetVertices();

                    Array vertices = verticesObject as Array;

                    if (vertices != null)
                    {
                        info.VertexCount += vertices.Length;
                        foreach (object vertex in vertices)
                        {
                            ComHelper.SafeRelease(vertex);
                        }
                    }

                    // =================================
                    // 2. ANALYZE EDGES
                    // =================================

                    object edgesObject = body.GetEdges();

                    Array edges = edgesObject as Array;

                    if (edges == null)
                        continue;

                    foreach (object edgeObject in edges)
                    {
                        Curve edgeCurve = null;
                        try
                        {
                            Edge edge = edgeObject as Edge;

                            if (edge == null)
                                continue;

                            info.EdgeCount++;

                            // GET CURVE
                            edgeCurve = edge.GetCurve();

                            if (edgeCurve == null)
                            {
                                info.OtherEdgeCount++;
                                continue;
                            }

                            // CLASSIFY EDGE
                            if (edgeCurve.IsLine())
                            {
                                info.LineEdgeCount++;
                            }
                            else if (edgeCurve.IsCircle())
                            {
                                info.CircleEdgeCount++;
                            }
                            else if (edgeCurve.IsEllipse())
                            {
                                info.EllipseEdgeCount++;
                            }
                            else
                            {
                                info.OtherEdgeCount++;
                            }

                            // =================================
                            // 3. CALCULATE EDGE LENGTH
                            // =================================

                            try
                            {
                                double startParam = 0;
                                double endParam = 0;

                                bool isClosed = false;
                                bool isPeriodic = false;

                                bool success = edgeCurve.GetEndParams(
                                    out startParam,
                                    out endParam,
                                    out isClosed,
                                    out isPeriodic);

                                if (success)
                                {
                                    double edgeLength =
                                        edgeCurve.GetLength3(
                                            startParam,
                                            endParam);

                                    if (edgeLength > 0)
                                    {
                                        info.TotalEdgeLength +=
                                            edgeLength * METER_TO_MM;
                                    }
                                }
                            }
                            catch
                            {
                                // Skip length if SolidWorks
                                // cannot calculate this curve.
                            }
                        }
                        finally
                        {
                            ComHelper.SafeRelease(edgeCurve, edgeObject);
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