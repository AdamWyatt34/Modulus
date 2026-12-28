namespace Modulus.Cli.Infrastructure;

public interface IProcessRunner
{
    string? FindOnPath(string command);

    Task<int> RunAsync(
        string command,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        CancellationToken cancellationToken = default);
}
