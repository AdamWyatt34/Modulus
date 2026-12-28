using System.CommandLine;
using Modulus.Cli.Commands;
using Modulus.Cli.Infrastructure;

var fileSystem = new FileSystem();
var processRunner = new ProcessRunner();
var consoleOutput = new ConsoleOutput();

var rootCommand = new RootCommand("Modulus - Modular Monolith CLI scaffolding tool");

rootCommand.Subcommands.Add(InitCommand.Create(fileSystem, processRunner, consoleOutput));
rootCommand.Subcommands.Add(AddModuleCommand.Create(fileSystem, processRunner, consoleOutput));
rootCommand.Subcommands.Add(RemoveModuleCommand.Create(fileSystem, processRunner, consoleOutput));
rootCommand.Subcommands.Add(AddWebCommand.Create(fileSystem, processRunner, consoleOutput));
rootCommand.Subcommands.Add(AddEntityCommand.Create(fileSystem, consoleOutput));
rootCommand.Subcommands.Add(AddCommandCommand.Create(fileSystem, consoleOutput));
rootCommand.Subcommands.Add(AddQueryCommand.Create(fileSystem, consoleOutput));
rootCommand.Subcommands.Add(AddEndpointCommand.Create(fileSystem, consoleOutput));
rootCommand.Subcommands.Add(AddEventCommand.Create(fileSystem, consoleOutput));
rootCommand.Subcommands.Add(AddConsumerCommand.Create(fileSystem, consoleOutput));
rootCommand.Subcommands.Add(AddMigrationCommand.Create(fileSystem, processRunner, consoleOutput));
rootCommand.Subcommands.Add(ListModulesCommand.Create(fileSystem, consoleOutput));
rootCommand.Subcommands.Add(ListArtifactsCommands.CreateListEvents(fileSystem, consoleOutput));
rootCommand.Subcommands.Add(ListArtifactsCommands.CreateListConsumers(fileSystem, consoleOutput));
rootCommand.Subcommands.Add(ListArtifactsCommands.CreateListEntities(fileSystem, consoleOutput));
rootCommand.Subcommands.Add(OutboxCommand.Create(fileSystem, consoleOutput));
rootCommand.Subcommands.Add(InboxCommand.Create(fileSystem, consoleOutput));
rootCommand.Subcommands.Add(DlqCommand.Create(fileSystem, consoleOutput));
rootCommand.Subcommands.Add(DoctorCommand.Create(fileSystem, consoleOutput));
rootCommand.Subcommands.Add(UpgradeCommand.Create(fileSystem, consoleOutput));
rootCommand.Subcommands.Add(VersionCommand.Create(consoleOutput));

return await rootCommand.Parse(args).InvokeAsync();
