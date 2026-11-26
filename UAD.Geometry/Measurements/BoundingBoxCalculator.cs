
using System;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using UAD.Geometry.Models;

namespace UAD.Geometry.Measurements
{
    public class BoundingBoxCalculator
    {
        private const double METER_TO_MM = 1000.0;
        private const double M3_TO_MM3 = 1000000000.0;

        public GeometryInfo Calculate(ModelDoc2 model)
        {
            if (model == null)
            {
                throw new ArgumentNullException(
                    "model",
                    "SolidWorks model is null.");
            }

            if (model.GetType() !=
                (int)swDocumentTypes_e.swDocPART)
            {
                throw new InvalidOperationException(
                    "Document must be a SolidWorks Part.");
            }

            GeometryInfo info = new GeometryInfo();

            // 1. MODEL INFORMATION
            info.PartName = model.GetTitle();
            info.FilePath = model.GetPathName();

            // 2. GET PART DOCUMENT
            PartDoc part = (PartDoc)model;

            // 3. GET BOUNDING BOX
            object boxObject = part.GetPartBox(true);

            Array box = boxObject as Array;

            if (box == null || box.Length < 6)
            {
                throw new Exception(
                    "Cannot read Part Bounding Box.");
            }

            info.MinX =
                Convert.ToDouble(box.GetValue(0))
                * METER_TO_MM;

            info.MinY =
                Convert.ToDouble(box.GetValue(1))
                * METER_TO_MM;

            info.MinZ =
                Convert.ToDouble(box.GetValue(2))
                * METER_TO_MM;

            info.MaxX =
                Convert.ToDouble(box.GetValue(3))
                * METER_TO_MM;

            info.MaxY =
                Convert.ToDouble(box.GetValue(4))
                * METER_TO_MM;

            info.MaxZ =
                Convert.ToDouble(box.GetValue(5))
                * METER_TO_MM;

            info.LengthX = info.MaxX - info.MinX;
            info.WidthY = info.MaxY - info.MinY;
            info.HeightZ = info.MaxZ - info.MinZ;

            // 4. GET SOLID BODIES
            object bodiesObject = part.GetBodies2(
                (int)swBodyType_e.swSolidBody,
                true);

            Array bodies = bodiesObject as Array;

            if (bodies == null)
            {
                info.SolidBodyCount = 0;
            }
            else
            {
                info.SolidBodyCount = bodies.Length;
                foreach (object body in bodies)
                {
                    ComHelper.SafeRelease(body);
                }
            }

            // 5. GET VOLUME
            // Use MassProperty instead of Body2.GetVolume()

            if (info.SolidBodyCount > 0)
            {
                MassProperty massProperty = null;
                try
                {
                    massProperty = model.Extension.CreateMassProperty();

                    if (massProperty == null)
                    {
                        throw new Exception(
                            "Cannot create MassProperty.");
                    }

                    // Use SI system units (meter, kg, second)
                    massProperty.UseSystemUnits = true;

                    info.Volume =
                        massProperty.Volume * M3_TO_MM3;
                }
                finally
                {
                    ComHelper.SafeRelease(massProperty);
                }
            }

            return info;
        }
    }
}
