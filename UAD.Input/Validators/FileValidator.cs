
using System.IO;

namespace UAD.Input.Validators
{
    public class FileValidator
    {
        public bool IsSupportedFile(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                return false;

            if (!File.Exists(filePath))
                return false;

            string extension =
                Path.GetExtension(filePath).ToLowerInvariant();

            return extension == ".sldprt"
                || extension == ".step"
                || extension == ".stp";
        }
    }
}
