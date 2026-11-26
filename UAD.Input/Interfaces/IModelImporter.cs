
using UAD.Input.Models;

namespace UAD.Input.Interfaces
{
    public interface IModelImporter
    {
        ImportResult Import(string filePath);
    }
}
