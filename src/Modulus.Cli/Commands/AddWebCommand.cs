using System.CommandLine;
using Modulus.Cli.Handlers;
using Modulus.Cli.Infrastructure;

namespace Modulus.Cli.Commands;

public static class AddWebCommand
{
    public static Command Create(IFileSystem fileSystem, IProcessRunner processRunner, IConsoleOutput console)
    {
        var solution = new Option<string?>("--solution", "-s") { Description = "Solution file or directory." };
        var dryRun = new Option<bool>("--dry-run") { Description = "Preview files, edits and commands." };
        var noRestore = new Option<bool>("--no-restore") { Description = "Skip dotnet restore and npm commands." };
        var command = new Command("add-web", "Add a React frontend to an existing solution")
        {
            solution,
            dryRun,
            noRestore,
        };

        command.SetAction(async result =>
        {
            var handler = new AddWebHandler(fileSystem, processRunner, console, new SolutionFinder(fileSystem));
            return await handler.ExecuteAsync(result.GetValue(solution), result.GetValue(dryRun), result.GetValue(noRestore));
        });
        return command;
    }
}
