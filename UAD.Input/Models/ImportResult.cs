
namespace UAD.Input.Models
{
    public class ImportResult
    {
        public bool Success { get; set; }

        public string FilePath { get; set; }

        public string FileType { get; set; }

        public string ErrorMessage { get; set; }
    }
}

