
using System;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using UAD.Geometry.Models;

namespace UAD.Geometry.Faces
{
    public class FaceAnalyzer
    {
        public void Analyze(ModelDoc2 model, GeometryInfo info)
        {
            if (model == null)
                throw new ArgumentNullException("model");

            if (info == null)
                throw new ArgumentNullException("info");

            if (model.GetType() !=
                (int)swDocumentTypes_e.swDocPART)
            {
                throw new InvalidOperationException(
                    "Document must be a SolidWorks Part.");
            }

            // Reset Face counters
            info.FaceCount = 0;
            info.PlaneFaceCount = 0;
            info.CylinderFaceCount = 0;
            info.ConeFaceCount = 0;
            info.SphereFaceCount = 0;
            info.OtherFaceCount = 0;

            // Get Part
            PartDoc part = (PartDoc)model;

            // Get Solid Bodies
            object bodiesObject = part.GetBodies2(
                (int)swBodyType_e.swSolidBody,
                true);

            Array bodies = bodiesObject as Array;

            if (bodies == null)
                return;

            // Analyze each Body
            foreach (object bodyObject in bodies)
            {
                try
                {
                    Body2 body = bodyObject as Body2;

                    if (body == null)
                        continue;

                    object facesObject = body.GetFaces();

                    Array faces = facesObject as Array;

                    if (faces == null)
                        continue;

                    // Analyze each Face
                    foreach (object faceObject in faces)
                    {
                        Surface surface = null;
                        try
                        {
                            Face2 face = faceObject as Face2;

                            if (face == null)
                                continue;

                            info.FaceCount++;

                            surface = face.GetSurface();

                            if (surface == null)
                            {
                                info.OtherFaceCount++;
                                continue;
                            }

                            // Planar Face
                            if (surface.IsPlane())
                            {
                                info.PlaneFaceCount++;
                            }
                            // Cylindrical Face
                            else if (surface.IsCylinder())
                            {
                                info.CylinderFaceCount++;
                            }
                            // Conical Face
                            else if (surface.IsCone())
                            {
                                info.ConeFaceCount++;
                            }
                            // Spherical Face
                            else if (surface.IsSphere())
                            {
                                info.SphereFaceCount++;
                            }
                            // Other Surface
                            else
                            {
                                info.OtherFaceCount++;
                            }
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
