using System.CommandLine;
using Modulus.Cli.Handlers;
using Modulus.Cli.Infrastructure;

namespace Modulus.Cli.Commands;

public static class OutboxCommand
{
    public static Command Create(IFileSystem fileSystem, IConsoleOutput console)
        => Create(fileSystem, console, OutboxStoreFactory.Create);

    internal static Command Create(IFileSystem fileSystem, IConsoleOutput console,
        Func<OutboxConnection, IOutboxAdminSession> sessionFactory)
    {
        var connectionStringOption = new Option<string?>("--connection-string")
        {
            Description = "Database connection string. If omitted, read from ConnectionStrings:Default in --config (or ./appsettings.json).",
        };

        var configOption = new Option<string?>("--config")
        {
            Description = "Path to appsettings.json (default: ./appsettings.json in the current directory).",
        };

        var schemaOption = new Option<string?>("--schema")
        {
            Description = "SQL Server schema containing the module's messaging tables.",
        };

        var providerOption = new Option<OutboxProvider>("--provider")
        {
            Description = "EF Core provider for the outbox database.",
            DefaultValueFactory = _ => OutboxProvider.SqlServer,
        };

        var handler = new OutboxHandler(fileSystem, console, sessionFactory);

        var listFailed = new Command("list-failed", "List dead-lettered outbox messages whose attempt count exceeds the retry threshold.");
        var maxAttemptsOption = new Option<int>("--max-attempts")
        {
            Description = "Threshold above which a message is considered dead-lettered. Should match MessagingOptions.RetryPolicy.MaxAttempts (default: 5).",
            DefaultValueFactory = _ => 5,
        };
        listFailed.Options.Add(connectionStringOption);
        listFailed.Options.Add(configOption);
        listFailed.Options.Add(providerOption);
        listFailed.Options.Add(schemaOption);
        listFailed.Options.Add(maxAttemptsOption);
        listFailed.SetAction(async parseResult =>
        {
            var connection = handler.ResolveConnection(
                parseResult.GetValue(connectionStringOption),
                parseResult.GetValue(configOption),
                parseResult.GetValue(providerOption),
                parseResult.GetValue(schemaOption));

            if (connection is null)
                return 1;

            return await handler.ListFailedAsync(connection, parseResult.GetValue(maxAttemptsOption));
        });

        var messageIdArgument = new Argument<Guid>("messageId")
        {
            Description = "The outbox message identifier (Guid).",
        };

        var retry = new Command("retry", "Reset attempt count and clear the last-error so the outbox processor will retry the message.");
        retry.Arguments.Add(messageIdArgument);
        retry.Options.Add(connectionStringOption);
        retry.Options.Add(configOption);
        retry.Options.Add(providerOption);
        retry.Options.Add(schemaOption);
        retry.SetAction(async parseResult =>
        {
            var connection = handler.ResolveConnection(
                parseResult.GetValue(connectionStringOption),
                parseResult.GetValue(configOption),
                parseResult.GetValue(providerOption),
                parseResult.GetValue(schemaOption));

            if (connection is null)
                return 1;

            return await handler.RetryAsync(connection, parseResult.GetValue(messageIdArgument));
        });

        var purge = new Command("purge", "Permanently delete an outbox message.");
        purge.Arguments.Add(messageIdArgument);
        purge.Options.Add(connectionStringOption);
        purge.Options.Add(configOption);
        purge.Options.Add(providerOption);
        purge.Options.Add(schemaOption);
        purge.SetAction(async parseResult =>
        {
            var connection = handler.ResolveConnection(
                parseResult.GetValue(connectionStringOption),
                parseResult.GetValue(configOption),
                parseResult.GetValue(providerOption),
                parseResult.GetValue(schemaOption));

            if (connection is null)
                return 1;

            return await handler.PurgeAsync(connection, parseResult.GetValue(messageIdArgument));
        });

        var purgeProcessed = new Command(
            "purge-processed",
            "Bulk-delete successfully published outbox messages older than a retention age. Without --confirm, reports what would be deleted.");
        var olderThanDaysOption = new Option<int>("--older-than-days")
        {
            Description = "Purge processed messages whose ProcessedAt is older than this many days (default: 7).",
            DefaultValueFactory = _ => 7,
        };
        var batchSizeOption = new Option<int>("--batch-size")
        {
            Description = "Maximum rows deleted per round trip; batches repeat until drained (default: 500).",
            DefaultValueFactory = _ => 500,
        };
        var confirmOption = new Option<bool>("--confirm")
        {
            Description = "Actually delete. Without this flag the command only reports the matching row count.",
        };
        purgeProcessed.Options.Add(connectionStringOption);
        purgeProcessed.Options.Add(configOption);
        purgeProcessed.Options.Add(providerOption);
        purgeProcessed.Options.Add(schemaOption);
        purgeProcessed.Options.Add(olderThanDaysOption);
        purgeProcessed.Options.Add(batchSizeOption);
        purgeProcessed.Options.Add(confirmOption);
        purgeProcessed.SetAction(async parseResult =>
        {
            var connection = handler.ResolveConnection(
                parseResult.GetValue(connectionStringOption),
                parseResult.GetValue(configOption),
                parseResult.GetValue(providerOption),
                parseResult.GetValue(schemaOption));

            if (connection is null)
                return 1;

            return await handler.PurgeProcessedAsync(
                connection,
                parseResult.GetValue(olderThanDaysOption),
                parseResult.GetValue(batchSizeOption),
                parseResult.GetValue(confirmOption));
        });

        var outbox = new Command("outbox", "Inspect and operate the transactional outbox.")
        {
            listFailed,
            retry,
            purge,
            purgeProcessed,
        };

        return outbox;
    }
}
