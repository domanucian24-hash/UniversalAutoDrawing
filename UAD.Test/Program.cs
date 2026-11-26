
using System;
using System.IO;
using SolidWorks.Interop.sldworks;

using UAD.Input.Services;
using UAD.Geometry.Models;
using UAD.Geometry.Measurements;
using UAD.Geometry.Faces;
using UAD.Geometry.Edges;
using UAD.Geometry.Features;

namespace UAD.Test
{
    class Program
    {
        static void Main(string[] args)
        {
            Console.WriteLine(
                "====================================");

            Console.WriteLine(
                "       UAD GEOMETRY ANALYSIS");

            Console.WriteLine(
                "====================================");

            try
            {
                // STEP 1: CONNECT SOLIDWORKS
                SolidWorksConnection connection =
                    new SolidWorksConnection();

                Console.WriteLine();
                Console.WriteLine(
                    "Connecting to SolidWorks...");

                if (!connection.Connect(true))
                {
                    throw new Exception(
                        connection.LastError);
                }

                Console.WriteLine(
                    "Connected successfully!");

                // STEP 2: INPUT FILE PATH
                Console.WriteLine();
                Console.WriteLine(
                    "Enter SLDPRT file path:");

                string filePath = Console.ReadLine();

                filePath = filePath.Trim().Trim('"');

                if (!File.Exists(filePath))
                {
                    throw new FileNotFoundException(
                        "SLDPRT file not found.",
                        filePath);
                }

                // STEP 3: OPEN PART
                SolidWorksDocumentService documentService =
                    new SolidWorksDocumentService(connection);

                ModelDoc2 model =
                    documentService.OpenPart(filePath);

                Console.WriteLine();
                Console.WriteLine(
                    "Part opened successfully!");

                // STEP 4: CALCULATE GEOMETRY
                Console.WriteLine();
                Console.WriteLine(
                    "Analyzing geometry...");

                BoundingBoxCalculator calculator =
                    new BoundingBoxCalculator();

                GeometryInfo info =
                    calculator.Calculate(model);

                // FACE ANALYSIS
                FaceAnalyzer faceAnalyzer = new FaceAnalyzer();

                faceAnalyzer.Analyze(model, info);

                EdgeAnalyzer edgeAnalyzer = new EdgeAnalyzer();
                edgeAnalyzer.Analyze(model, info);

                // HOLE ANALYSIS

                HoleAnalyzer holeAnalyzer = new HoleAnalyzer();
                holeAnalyzer.Analyze(model, info);

                Console.WriteLine();
                Console.WriteLine("========== HOLE RECOGNITION ANALYSIS ==========");

                foreach (HoleInfo hole in info.Holes)
                {
                    Console.WriteLine();
                    Console.WriteLine("Feature: " + hole.FeatureName);
                    Console.WriteLine("Wizard Type: " + hole.HoleWizardType);

                    Console.WriteLine("Through Hole: " + hole.IsThrough);
                    Console.WriteLine("Blind Hole: " + hole.IsBlind);
                    Console.WriteLine("Threaded Hole: " + hole.IsThreaded);
                    Console.WriteLine("Counterbore: " + hole.IsCounterbore);
                    Console.WriteLine("Countersink: " + hole.IsCountersink);

                    Console.WriteLine("Diameter (mm): " +
                        hole.Diameter.ToString("N3"));

                    Console.WriteLine("Depth (mm): " +
                        hole.Depth.ToString("N3"));

                    Console.WriteLine("Counterbore Diameter (mm): " +
                        hole.CounterboreDiameter.ToString("N3"));

                    Console.WriteLine("Counterbore Depth (mm): " +
                        hole.CounterboreDepth.ToString("N3"));

                    Console.WriteLine("Countersink Diameter (mm): " +
                        hole.CountersinkDiameter.ToString("N3"));

                    Console.WriteLine("Countersink Angle: " +
                        hole.CountersinkAngle.ToString("N3"));

                    Console.WriteLine("Thread Diameter (mm): " +
                        hole.ThreadDiameter.ToString("N3"));

                    Console.WriteLine("Thread Depth (mm): " +
                        hole.ThreadDepth.ToString("N3"));

                    Console.WriteLine("Thread Class: " + hole.ThreadClass);
                }

                Console.WriteLine();
                Console.WriteLine("Total Recognized Holes: " + info.Holes.Count);

                // STEP 5: DISPLAY RESULTS
                Console.WriteLine();
                Console.WriteLine(
                    "========== MODEL INFORMATION ==========");

                Console.WriteLine(
                    "Part Name: " + info.PartName);

                Console.WriteLine(
                    "File Path: " + info.FilePath);

                Console.WriteLine();
                Console.WriteLine(
                    "========== BOUNDING BOX (mm) ==========");

                Console.WriteLine(
                    "Min X: " + info.MinX.ToString("N3"));

                Console.WriteLine(
                    "Min Y: " + info.MinY.ToString("N3"));

                Console.WriteLine(
                    "Min Z: " + info.MinZ.ToString("N3"));

                Console.WriteLine(
                    "Max X: " + info.MaxX.ToString("N3"));

                Console.WriteLine(
                    "Max Y: " + info.MaxY.ToString("N3"));

                Console.WriteLine(
                    "Max Z: " + info.MaxZ.ToString("N3"));

                Console.WriteLine();
                Console.WriteLine(
                    "========== TOTAL DIMENSIONS ==========");

                Console.WriteLine(
                    "Length X: " + info.LengthX.ToString("N3"));

                Console.WriteLine(
                    "Width Y: " + info.WidthY.ToString("N3"));

                Console.WriteLine(
                    "Height Z: " + info.HeightZ.ToString("N3"));

                Console.WriteLine();
                Console.WriteLine(
                    "========== BODY INFORMATION ==========");

                Console.WriteLine(
                    "Solid Body Count: " +
                    info.SolidBodyCount);

                Console.WriteLine();
                Console.WriteLine("========== EDGE ANALYSIS ==========");
                Console.WriteLine("Total Edges: " + info.EdgeCount);
                Console.WriteLine("Total Vertices: " + info.VertexCount);

                Console.WriteLine("Line Edges: " + info.LineEdgeCount);
                Console.WriteLine("Circle Edges: " + info.CircleEdgeCount);
                Console.WriteLine("Ellipse Edges: " + info.EllipseEdgeCount);
                Console.WriteLine("Other Edges: " + info.OtherEdgeCount);

                Console.WriteLine(
                    "Total Edge Length (mm): " +
                    info.TotalEdgeLength.ToString("N3"));

                Console.WriteLine();

                Console.WriteLine("========== FACE ANALYSIS ==========");

                Console.WriteLine(
                    "Total Faces: " + info.FaceCount);

                Console.WriteLine(
                    "Planar Faces: " + info.PlaneFaceCount);

                Console.WriteLine(
                    "Cylindrical Faces: " + info.CylinderFaceCount);

                Console.WriteLine(
                    "Conical Faces: " + info.ConeFaceCount);

                Console.WriteLine(
                    "Spherical Faces: " + info.SphereFaceCount);

                Console.WriteLine(
                    "Other Faces: " + info.OtherFaceCount);

                Console.WriteLine();

                // CYLINDER ANALYSIS

                Console.WriteLine();
                Console.WriteLine("========== CYLINDER ANALYSIS ==========");

                Console.WriteLine(
                    "Cylinder Parameter Count: " +
                    info.CylinderParameterCount);

                Console.WriteLine(
                    "Minimum Cylinder Diameter (mm): " +
                    info.MinCylinderDiameter.ToString("N3"));

                Console.WriteLine(
                    "Maximum Cylinder Diameter (mm): " +
                    info.MaxCylinderDiameter.ToString("N3"));

                // DETAIL CYLINDER INFORMATION

                Console.WriteLine();
                Console.WriteLine("========== CYLINDER DETAILS ==========");

                for (int i = 0; i < info.Cylinders.Count; i++)
                {
                    CylinderInfo cylinder = info.Cylinders[i];

                    Console.WriteLine();
                    Console.WriteLine("Cylinder Face: " + (i + 1));

                    Console.WriteLine(
                        "Diameter (mm): " +
                        cylinder.Diameter.ToString("N3"));

                    Console.WriteLine(
                        "Radius (mm): " +
                        cylinder.Radius.ToString("N3"));

                    Console.WriteLine(
                        "Origin X: " +
                        cylinder.OriginX.ToString("N3"));

                    Console.WriteLine(
                        "Origin Y: " +
                        cylinder.OriginY.ToString("N3"));

                    Console.WriteLine(
                        "Origin Z: " +
                        cylinder.OriginZ.ToString("N3"));

                    Console.WriteLine(
                        "Axis Direction: " +
                        cylinder.DirectionX.ToString("N3") + ", " +
                        cylinder.DirectionY.ToString("N3") + ", " +
                        cylinder.DirectionZ.ToString("N3"));
                }

                Console.WriteLine(
                    "========== PHYSICAL INFORMATION ==========");

                Console.WriteLine(
                    "Volume (mm3): " +
                    info.Volume.ToString("N3"));

                Console.WriteLine();
                Console.WriteLine(
                    "GEOMETRY ANALYSIS COMPLETED!");

            }
            catch (Exception ex)
            {
                Console.WriteLine();
                Console.WriteLine("ERROR:");
                Console.WriteLine(ex.ToString());
            }

            Console.WriteLine();
            Console.WriteLine(
                "Press any key to exit...");

            Console.ReadKey();
        }
    }
}
