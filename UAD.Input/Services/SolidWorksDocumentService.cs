
using System;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using UAD.Input.Services;

namespace UAD.Input.Services
{
    public class SolidWorksDocumentService
    {
        private readonly SolidWorksConnection _connection;

        public SolidWorksDocumentService(
            SolidWorksConnection connection)
        {
            _connection = connection;
        }

        public ModelDoc2 OpenPart(string filePath)
        {
            if (_connection == null ||
                !_connection.IsConnected())
            {
                throw new InvalidOperationException(
                    "Chưa kết nối với SolidWorks.");
            }

            if (string.IsNullOrWhiteSpace(filePath) ||
                !System.IO.File.Exists(filePath))
            {
                throw new ArgumentException(
                    "Không tìm thấy file SLDPRT.");
            }

            int errors = 0;
            int warnings = 0;

            ModelDoc2 model = _connection.Application.OpenDoc6(
                filePath,
                (int)swDocumentTypes_e.swDocPART,
                (int)swOpenDocOptions_e.swOpenDocOptions_Silent,
                "",
                ref errors,
                ref warnings
            );

            if (model == null)
            {
                throw new Exception(
                    "Không mở được file. SolidWorks error code: "
                    + errors);
            }

            return model;
        }
    }
}
