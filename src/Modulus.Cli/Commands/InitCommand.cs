using System.CommandLine;
using Modulus.Cli.Handlers;
using Modulus.Cli.Infrastructure;

namespace Modulus.Cli.Commands;

public static class InitCommand
{
    public static Command Create(IFileSystem fileSystem, IProcessRunner processRunner, IConsoleOutput console)
    {
        var solutionNameArg = new Argument<string>("solution-name")
        {
            Description = "PascalCase name of the solution to create",
        };

        var outputOption = new Option<string?>("--output")
        {
            Description = "Output directory (default: current directory)",
        };
        outputOption.Aliases.Add("-o");

        var webOption = new Option<bool>("--web")
        {
            Description = "Include a React frontend with a generated client for each module.",
        };

        var aspireOption = new Option<bool>("--aspire")
        {
            Description = "Include .NET Aspire AppHost and ServiceDefaults projects",
        };

        var transportOption = new Option<string>("--transport")
        {
            Description = "Messaging transport to pre-configure (inmemory, rabbitmq, azureservicebus)",
            DefaultValueFactory = _ => "inmemory",
        };

        var noGitOption = new Option<bool>("--no-git")
        {
            Description = "Skip git init and initial commit",
        };

        var modulusKitVersionOption = new Option<string?>("--modulus-kit-version")
        {
            Description = "Override the ModulusKit.* package version emitted into Directory.Packages.props (default: CLI's own version)",
        };

        var dryRunOption = new Option<bool>("--dry-run")
        {
            Description = "Print what would be created without writing any files or running any processes.",
        };

        var noRestoreOption = new Option<bool>("--no-restore")
        {
            Description = "Skip dotnet restore, npm install and npm run codegen.",
        };

        var ciOption = new Option<string?>("--ci")
        {
            Description = "Scaffold a CI workflow for the given provider (currently only 'github' is supported). Omit to skip.",
        };

        var dockerfileOption = new Option<bool>("--dockerfile")
        {
            Description = "Scaffold a multi-stage Dockerfile (and .dockerignore) building the WebApi host.",
        };

        var command = new Command("init", "Scaffold a new modular monolith solution")
        {
            solutionNameArg,
            outputOption,
            aspireOption,
            webOption,
            transportOption,
            noGitOption,
            modulusKitVersionOption,
            dryRunOption,
            noRestoreOption,
            ciOption,
            dockerfileOption,
        };

        command.SetAction(async parseResult =>
        {
            var solutionName = parseResult.GetValue(solutionNameArg)!;
            var output = parseResult.GetValue(outputOption);
            var aspire = parseResult.GetValue(aspireOption);
            var transport = parseResult.GetValue(transportOption)!;
            var noGit = parseResult.GetValue(noGitOption);
            var modulusKitVersion = parseResult.GetValue(modulusKitVersionOption);
            var dryRun = parseResult.GetValue(dryRunOption);
            var noRestore = parseResult.GetValue(noRestoreOption);
            var ci = parseResult.GetValue(ciOption);
            var dockerfile = parseResult.GetValue(dockerfileOption);

            if (transport is not ("inmemory" or "rabbitmq" or "azureservicebus"))
            {
                console.WriteError($"Invalid transport '{transport}'. Valid values: inmemory, rabbitmq, azureservicebus.");
                return 1;
            }

            var handler = new InitHandler(fileSystem, processRunner, console);
            return await handler.ExecuteAsync(
                solutionName,
                output ?? fileSystem.GetCurrentDirectory(),
                aspire,
                transport,
                noGit,
                modulusKitVersion,
                dryRun,
                noRestore,
                ci,
                dockerfile,
                parseResult.GetValue(webOption));
        });

        return command;
    }
}
