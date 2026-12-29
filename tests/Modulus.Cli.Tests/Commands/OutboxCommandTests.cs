using System.CommandLine;
using Modulus.Cli.Commands;
using Microsoft.EntityFrameworkCore;
using Modulus.Cli.Handlers;
using Modulus.Cli.Tests.Fakes;
using Modulus.Messaging.Abstractions;
using Modulus.Messaging.Outbox;
using Shouldly;
using Xunit;

namespace Modulus.Cli.Tests.Commands;

public class OutboxCommandTests
{
    [Theory]
    [InlineData("list-failed")]
    [InlineData("retry")]
    [InlineData("purge-processed")]
    [InlineData("purge")]
    public async Task Schema_reaches_each_table_and_is_part_of_the_model_key(string action)
    {
        OutboxConnection? captured = null;
        var command = OutboxCommand.Create(_fs, _console, connection =>
        {
            captured = connection;
            return new InMemoryOutboxAdminSession(NewInMemoryContext(Guid.NewGuid().ToString()));
        });
        var args = action is "retry" or "purge" ? $"{action} {Guid.NewGuid()}" : action;
        foreach (var schema in new[] { "orders", "shipping" })
        {
            captured = null;
            await command.Parse($"{args} --schema {schema} --connection-string placeholder").InvokeAsync();
            using var context = OutboxStoreFactory.CreateContext(captured.ShouldNotBeNull());
            var model = context.Model;
            var message = model.FindEntityType(typeof(OutboxMessage)).ShouldNotBeNull();
            message.GetSchema().ShouldBe(schema);
            message.GetTableName().ShouldBe("OutboxMessages");
        }

        captured = null;
        (await command.Parse($"{args} --schema orders --provider Sqlite").InvokeAsync()).ShouldBe(1);
        captured.ShouldBeNull();
        _console.ErrorLines.Last().ShouldContain("--schema");
    }

    [Theory]
    [InlineData(OutboxProvider.SqlServer, null, " For a module's own table, pass --schema with the module name in lower case.")]
    [InlineData(OutboxProvider.SqlServer, "orders", "")]
    [InlineData(OutboxProvider.Sqlite, null, "")]
    public async Task Database_errors_suggest_schema_only_for_unqualified_sql_server_tables(
        OutboxProvider provider, string? schema, string hint)
    {
        var handler = new OutboxHandler(_fs, _console, _ => throw new InvalidOperationException("Missing table."));
        var connection = new OutboxConnection("placeholder", provider, schema);

        (await handler.ListFailedAsync(connection, 5)).ShouldBe(1);
        _console.ErrorLines.Last().ShouldBe($"Failed to read the outbox database: Missing table.{hint}");
        (await handler.RetryAsync(connection, Guid.NewGuid())).ShouldBe(1);
        _console.ErrorLines.Last().ShouldBe($"Failed to reach the outbox database: Missing table.{hint}");
        (await handler.PurgeAsync(connection, Guid.NewGuid())).ShouldBe(1);
        _console.ErrorLines.Last().ShouldBe($"Failed to reach the outbox database: Missing table.{hint}");
        (await handler.PurgeProcessedAsync(connection, 7, 500, true)).ShouldBe(1);
        _console.ErrorLines.Last().ShouldBe($"Failed to purge the outbox database: Missing table.{hint}");
    }

    private readonly FakeFileSystem _fs = new();
    private readonly FakeConsole _console = new();

    private const string FakeConnection = "Server=test";
    private static OutboxConnection TestConnection => new(FakeConnection, OutboxProvider.SqlServer);

    private OutboxHandler CreateHandler(OutboxDbContext context)
    {
        return new OutboxHandler(_fs, _console, _ => new InMemoryOutboxAdminSession(context));
    }

    private static OutboxDbContext NewInMemoryContext(string databaseName)
    {
        var options = new DbContextOptionsBuilder<OutboxDbContext>()
            .UseInMemoryDatabase(databaseName)
            .Options;
        return new OutboxDbContext(options);
    }

    private static OutboxMessage NewMessage(int attempts, bool processed = false) => new()
    {
        Id = Guid.NewGuid(),
        EventType = "Sample.SomethingHappened, Sample",
        Payload = "{}",
        CreatedAt = DateTime.UtcNow.AddMinutes(-attempts),
        ProcessedAt = processed ? DateTime.UtcNow : null,
        Attempts = attempts,
        LastError = attempts > 0 ? $"boom #{attempts}" : null,
    };

    [Fact]
    public async Task ListFailed_returns_only_messages_with_attempts_at_or_above_threshold()
    {
        await using var context = NewInMemoryContext(nameof(ListFailed_returns_only_messages_with_attempts_at_or_above_threshold));

        context.OutboxMessages.AddRange(
            NewMessage(attempts: 0),                          // pending
            NewMessage(attempts: 2),                          // in-flight under threshold
            NewMessage(attempts: 5),                          // dead-lettered
            NewMessage(attempts: 6),                          // dead-lettered
            NewMessage(attempts: 5, processed: true));        // processed — excluded
        await context.SaveChangesAsync();

        var handler = CreateHandler(context);
        var exit = await handler.ListFailedAsync(TestConnection, maxAttempts: 5);

        exit.ShouldBe(0);
        _console.Lines.ShouldContain(l => l.StartsWith("Failed outbox messages (>= 5 attempts): 2"));
    }

    [Fact]
    public async Task ListFailed_with_no_dead_letters_writes_friendly_message()
    {
        await using var context = NewInMemoryContext(nameof(ListFailed_with_no_dead_letters_writes_friendly_message));
        context.OutboxMessages.Add(NewMessage(attempts: 0));
        await context.SaveChangesAsync();

        var handler = CreateHandler(context);
        var exit = await handler.ListFailedAsync(TestConnection, maxAttempts: 5);

        exit.ShouldBe(0);
        _console.Lines.ShouldContain("No failed outbox messages.");
    }

    [Fact]
    public async Task Retry_resets_attempts_and_clears_last_error()
    {
        await using var context = NewInMemoryContext(nameof(Retry_resets_attempts_and_clears_last_error));
        var msg = NewMessage(attempts: 7);
        context.OutboxMessages.Add(msg);
        await context.SaveChangesAsync();

        var handler = CreateHandler(context);
        var exit = await handler.RetryAsync(TestConnection, msg.Id);

        exit.ShouldBe(0);
        var stored = await context.OutboxMessages.AsNoTracking().FirstAsync(m => m.Id == msg.Id);
        stored.Attempts.ShouldBe(0);
        stored.LastError.ShouldBeNull();
        _console.SuccessLines.ShouldContain(l => l.Contains(msg.Id.ToString()));
    }

    [Fact]
    public async Task Retry_clears_a_stale_claim_so_the_row_is_immediately_reclaimable()
    {
        // An operator retry must win over an in-flight claim: a message a live dispatcher
        // instance still (or once) held the claim on must not stay locked out of the next poll
        // for the rest of that instance's lease just because an operator intervened.
        await using var context = NewInMemoryContext(nameof(Retry_clears_a_stale_claim_so_the_row_is_immediately_reclaimable));
        var msg = NewMessage(attempts: 7);
        msg.ClaimedBy = "some-instance:abc123";
        msg.ClaimedUntil = DateTime.UtcNow.AddMinutes(5);
        context.OutboxMessages.Add(msg);
        await context.SaveChangesAsync();

        var handler = CreateHandler(context);
        var exit = await handler.RetryAsync(TestConnection, msg.Id);

        exit.ShouldBe(0);
        var stored = await context.OutboxMessages.AsNoTracking().FirstAsync(m => m.Id == msg.Id);
        stored.ClaimedBy.ShouldBeNull();
        stored.ClaimedUntil.ShouldBeNull();
    }

    [Fact]
    public async Task Retry_with_unknown_id_reports_error_and_returns_nonzero()
    {
        await using var context = NewInMemoryContext(nameof(Retry_with_unknown_id_reports_error_and_returns_nonzero));

        var handler = CreateHandler(context);
        var exit = await handler.RetryAsync(TestConnection, Guid.NewGuid());

        exit.ShouldBe(1);
        _console.ErrorLines.ShouldContain(l => l.Contains("not found"));
    }

    [Fact]
    public async Task Purge_removes_the_message()
    {
        await using var context = NewInMemoryContext(nameof(Purge_removes_the_message));
        var msg = NewMessage(attempts: 7);
        context.OutboxMessages.Add(msg);
        await context.SaveChangesAsync();

        var handler = CreateHandler(context);
        var exit = await handler.PurgeAsync(TestConnection, msg.Id);

        exit.ShouldBe(0);
        (await context.OutboxMessages.AnyAsync(m => m.Id == msg.Id)).ShouldBeFalse();
    }

    [Fact]
    public async Task Purge_with_unknown_id_reports_error()
    {
        await using var context = NewInMemoryContext(nameof(Purge_with_unknown_id_reports_error));

        var handler = CreateHandler(context);
        var exit = await handler.PurgeAsync(TestConnection, Guid.NewGuid());

        exit.ShouldBe(1);
        _console.ErrorLines.ShouldContain(l => l.Contains("not found"));
    }

    [Fact]
    public void ResolveConnection_uses_explicit_connection_string_when_provided()
    {
        var handler = new OutboxHandler(_fs, _console, _ => throw new InvalidOperationException("not invoked"));

        var connection = handler.ResolveConnection("Server=explicit", configPath: null, OutboxProvider.SqlServer);

        connection.ShouldNotBeNull();
        connection!.ConnectionString.ShouldBe("Server=explicit");
        connection.Provider.ShouldBe(OutboxProvider.SqlServer);
    }

    [Fact]
    public void ResolveConnection_uses_ConnectionStrings_Default_when_present()
    {
        // The outbox is an EF Core database wired the same way every scaffolded DbContext is —
        // ConnectionStrings:Default — not the broker's Messaging:ConnectionString.
        _fs.SetCurrentDirectory(@"C:\app");
        _fs.SeedFile(@"C:\app\appsettings.json", """{ "ConnectionStrings": { "Default": "Server=default-db" } }""");

        var handler = new OutboxHandler(_fs, _console, _ => throw new InvalidOperationException("not invoked"));

        var connection = handler.ResolveConnection(connectionString: null, configPath: null, OutboxProvider.Sqlite);

        connection.ShouldNotBeNull();
        connection!.ConnectionString.ShouldBe("Server=default-db");
        connection.Provider.ShouldBe(OutboxProvider.Sqlite);
        _console.Lines.ShouldNotContain(l => l.Contains("Warning"));
    }

    [Fact]
    public void ResolveConnection_prefers_ConnectionStrings_Default_over_legacy_messaging_connection_string()
    {
        _fs.SetCurrentDirectory(@"C:\app");
        _fs.SeedFile(@"C:\app\appsettings.json", """
            {
              "ConnectionStrings": { "Default": "Server=default-db" },
              "Messaging": { "ConnectionString": "amqp://broker" }
            }
            """);

        var handler = new OutboxHandler(_fs, _console, _ => throw new InvalidOperationException("not invoked"));

        var connection = handler.ResolveConnection(connectionString: null, configPath: null, OutboxProvider.SqlServer);

        connection.ShouldNotBeNull();
        connection!.ConnectionString.ShouldBe("Server=default-db");
    }

    [Fact]
    public void ResolveConnection_falls_back_to_legacy_messaging_connection_string_with_warning()
    {
        // Older configs with no ConnectionStrings:Default at all still resolve (rather than
        // hard-failing), but a warning steers the user toward adding the correct entry — the
        // fallback value is the *broker* string, which is the wrong database connection string
        // for every real SQL/Sqlite provider.
        _fs.SetCurrentDirectory(@"C:\app");
        _fs.SeedFile(@"C:\app\appsettings.json", """{ "Messaging": { "ConnectionString": "Server=from-config" } }""");

        var handler = new OutboxHandler(_fs, _console, _ => throw new InvalidOperationException("not invoked"));

        var connection = handler.ResolveConnection(connectionString: null, configPath: null, OutboxProvider.Sqlite);

        connection.ShouldNotBeNull();
        connection!.ConnectionString.ShouldBe("Server=from-config");
        connection.Provider.ShouldBe(OutboxProvider.Sqlite);
        _console.Lines.ShouldContain(l => l.Contains("Warning") && l.Contains("Messaging:ConnectionString"));
    }

    [Fact]
    public void ResolveConnection_reports_missing_connection_strings_default_and_returns_null()
    {
        _fs.SetCurrentDirectory(@"C:\app");
        _fs.SeedFile(@"C:\app\appsettings.json", "{}");

        var handler = new OutboxHandler(_fs, _console, _ => throw new InvalidOperationException("not invoked"));

        var connection = handler.ResolveConnection(connectionString: null, configPath: null, OutboxProvider.SqlServer);

        connection.ShouldBeNull();
        _console.ErrorLines.ShouldContain(l => l.Contains("ConnectionStrings:Default"));
    }

    [Fact]
    public void ResolveConnection_reports_missing_appsettings_and_returns_null()
    {
        _fs.SetCurrentDirectory(@"C:\nowhere");

        var handler = new OutboxHandler(_fs, _console, _ => throw new InvalidOperationException("not invoked"));

        var connection = handler.ResolveConnection(connectionString: null, configPath: null, OutboxProvider.SqlServer);

        connection.ShouldBeNull();
        _console.ErrorLines.ShouldContain(l => l.Contains("not found"));
    }

    [Fact]
    public async Task ListFailed_session_factory_failure_reports_friendly_error()
    {
        // The store/session construction must happen inside the try — a bad connection string
        // (or any other failure while opening the outbox database) must produce a friendly
        // message rather than an unhandled exception.
        var handler = new OutboxHandler(_fs, _console, _ => throw new InvalidOperationException("bad connection string"));

        var exit = await handler.ListFailedAsync(TestConnection, maxAttempts: 5);

        exit.ShouldBe(1);
        _console.ErrorLines.ShouldContain(l => l.Contains("bad connection string"));
    }

    [Fact]
    public async Task PurgeProcessed_without_confirm_reports_count_and_deletes_nothing()
    {
        var store = new FakeOutboxAdminStore { CountResult = 12 };
        var handler = new OutboxHandler(_fs, _console, _ => new FakeOutboxAdminSession(store));

        var exit = await handler.PurgeProcessedAsync(TestConnection, olderThanDays: 7, batchSize: 500, confirm: false);

        exit.ShouldBe(0);
        store.PurgeCalls.ShouldBeEmpty();
        _console.Lines.ShouldContain(l => l.Contains("12 processed outbox message(s)"));
        _console.Lines.ShouldContain(l => l.Contains("--confirm"));
    }

    [Fact]
    public async Task PurgeProcessed_with_confirm_repeats_batches_until_drained()
    {
        var store = new FakeOutboxAdminStore();
        store.PurgeResults.Enqueue(500);
        store.PurgeResults.Enqueue(3);
        var handler = new OutboxHandler(_fs, _console, _ => new FakeOutboxAdminSession(store));

        var exit = await handler.PurgeProcessedAsync(TestConnection, olderThanDays: 3, batchSize: 500, confirm: true);

        exit.ShouldBe(0);
        store.PurgeCalls.Count.ShouldBe(2);
        _console.SuccessLines.ShouldContain(l => l.Contains("503 processed outbox message(s)"));
    }

    [Fact]
    public async Task PurgeProcessed_rejects_negative_older_than_days()
    {
        var store = new FakeOutboxAdminStore();
        var handler = new OutboxHandler(_fs, _console, _ => new FakeOutboxAdminSession(store));

        var exit = await handler.PurgeProcessedAsync(TestConnection, olderThanDays: -1, batchSize: 500, confirm: true);

        exit.ShouldBe(1);
        _console.ErrorLines.ShouldContain(l => l.Contains("--older-than-days"));
    }

    [Fact]
    public async Task PurgeProcessed_store_failure_reports_friendly_error()
    {
        var handler = new OutboxHandler(_fs, _console, _ => throw new InvalidOperationException("bad connection string"));

        var exit = await handler.PurgeProcessedAsync(TestConnection, olderThanDays: 7, batchSize: 500, confirm: true);

        exit.ShouldBe(1);
        _console.ErrorLines.ShouldContain(l => l.Contains("bad connection string"));
    }

    private sealed class InMemoryOutboxAdminSession(OutboxDbContext context) : IOutboxAdminSession
    {
        public IOutboxAdminStore Store { get; } = new EfOutboxAdminStore(context);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeOutboxAdminStore : IOutboxAdminStore
    {
        public int CountResult { get; set; }
        public Queue<int> PurgeResults { get; } = new();
        public List<(DateTime OlderThan, int BatchSize)> PurgeCalls { get; } = [];

        public Task<IReadOnlyList<OutboxMessage>> GetFailedAsync(int maxAttempts, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<OutboxMessage>>([]);

        public Task<bool> RetryAsync(Guid messageId, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<bool> PurgeAsync(Guid messageId, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<int> CountProcessedAsync(DateTime olderThanUtc, CancellationToken cancellationToken = default)
            => Task.FromResult(CountResult);

        public Task<int> PurgeProcessedAsync(DateTime olderThanUtc, int batchSize, CancellationToken cancellationToken = default)
        {
            PurgeCalls.Add((olderThanUtc, batchSize));
            return Task.FromResult(PurgeResults.Count > 0 ? PurgeResults.Dequeue() : 0);
        }
    }

    private sealed class FakeOutboxAdminSession(IOutboxAdminStore store) : IOutboxAdminSession
    {
        public IOutboxAdminStore Store { get; } = store;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
