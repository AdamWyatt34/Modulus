namespace Modulus.Cli.Infrastructure;

public interface IFileSystem
{
    void CreateDirectory(string path);
    void DeleteDirectory(string path, bool recursive);
    void DeleteFile(string path);
    void WriteAllText(string path, string content);
    bool FileExists(string path);
    bool DirectoryExists(string path);
    string ReadAllText(string path);
    IReadOnlyList<string> GetDirectories(string path);
    IReadOnlyList<string> GetFiles(string path, string searchPattern, SearchOption searchOption);
    string GetCurrentDirectory();
    string GetFullPath(string path);
    string? GetDirectoryName(string path);
    string GetFileName(string path);
}
