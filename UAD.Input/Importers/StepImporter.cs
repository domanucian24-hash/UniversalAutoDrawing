
using UAD.Input.Interfaces;
using UAD.Input.Models;

namespace UAD.Input.Importers
{
    public class StepImporter : IModelImporter
    {
        public ImportResult Import(string filePath)
        {
            ImportResult result = new ImportResult();

            result.FilePath = filePath;
            result.FileType = "STEP";

            // TODO: Implement SolidWorks STEP import

            result.Success = false;
            result.ErrorMessage =
                "STEP importer chưa được triển khai.";

            return result;
        }
    }
}
