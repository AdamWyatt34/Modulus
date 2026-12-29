using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Modulus.Messaging.DependencyInjection;
using Modulus.Messaging.Inbox;
using Modulus.Messaging.Outbox;
using Shouldly;
using Xunit;

namespace Modulus.Messaging.Tests.DependencyInjection;

public class UseModulusMessagingMigrationsAsyncTests
{
    [Fact]
    public async Task NoContextsRegistered_doesNotThrow()
    {
        var services = new ServiceCollection();
        await using var host = new TestHost(services.BuildServiceProvider());

        await host.UseModulusMessagingMigrationsAsync();
    }

    [Fact]
    public async Task OutboxRegistered_doesNotThrow()
    {
        // InMemory provider treats MigrateAsync as a no-op (EnsureCreated). The test asserts
        // that registering only one of the two contexts is safe: the other lookup must skip
        // silently rather than throw.
        var services = new ServiceCollection();
        services.AddDbContext<OutboxDbContext>(o =>
            o.UseInMemoryDatabase(nameof(OutboxRegistered_doesNotThrow)));

        await using var host = new TestHost(services.BuildServiceProvider());

        await host.UseModulusMessagingMigrationsAsync();
    }

    [Fact]
    public async Task InboxRegistered_doesNotThrow()
    {
        var services = new ServiceCollection();
        services.AddDbContext<InboxDbContext>(o =>
            o.UseInMemoryDatabase(nameof(InboxRegistered_doesNotThrow)));

        await using var host = new TestHost(services.BuildServiceProvider());

        await host.UseModulusMessagingMigrationsAsync();
    }

    [Fact]
    public async Task BothContextsRegistered_doesNotThrow()
    {
        var services = new ServiceCollection();
        services.AddDbContext<OutboxDbContext>(o =>
            o.UseInMemoryDatabase($"outbox-{nameof(BothContextsRegistered_doesNotThrow)}"));
        services.AddDbContext<InboxDbContext>(o =>
            o.UseInMemoryDatabase($"inbox-{nameof(BothContextsRegistered_doesNotThrow)}"));

        await using var host = new TestHost(services.BuildServiceProvider());

        await host.UseModulusMessagingMigrationsAsync();
    }

    [Fact]
    public async Task NullHost_throws()
    {
        IHost host = null!;
        await Should.ThrowAsync<ArgumentNullException>(() => host.UseModulusMessagingMigrationsAsync());
    }

    [Fact]
    public async Task RelationalProvider_doesNotThrow_whenNoMigrationsExist()
    {
        // EF Core 11 throws if MigrateAsync runs against the provider-agnostic assembly.
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        var services = new ServiceCollection();
        services.AddDbContext<OutboxDbContext>(o => o.UseSqlite(connection));
        services.AddDbContext<InboxDbContext>(o => o.UseSqlite(connection));

        await using var host = new TestHost(services.BuildServiceProvider());

        await host.UseModulusMessagingMigrationsAsync();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task SingleContext_appliesOnlyAvailableMigrations(bool outbox, bool hasMigration)
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        void Configure(DbContextOptionsBuilder options)
        {
            options.UseSqlite(connection, sqlite =>
            {
                if (hasMigration)
                    sqlite.MigrationsAssembly(typeof(UseModulusMessagingMigrationsAsyncTests).Assembly.GetName().Name);
            });
        }

        var services = new ServiceCollection();
        if (outbox)
            services.AddDbContext<OutboxDbContext>(Configure);
        else
            services.AddDbContext<InboxDbContext>(Configure);

        await using var host = new TestHost(services.BuildServiceProvider());
        await host.UseModulusMessagingMigrationsAsync();

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table'";
        await using var reader = await command.ExecuteReaderAsync();
        var tables = new List<string>();
        while (await reader.ReadAsync())
            tables.Add(reader.GetString(0));

        if (hasMigration)
            tables.ShouldContain(outbox ? "OutboxProbe" : "InboxProbe");
        else
            tables.ShouldBeEmpty();
    }

    [DbContext(typeof(OutboxDbContext))]
    [Migration("20260101000000_CreateOutboxProbe")]
    public sealed class CreateOutboxProbe : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql("CREATE TABLE OutboxProbe (Id INTEGER PRIMARY KEY)");
    }

    [DbContext(typeof(InboxDbContext))]
    [Migration("20260101000001_CreateInboxProbe")]
    public sealed class CreateInboxProbe : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql("CREATE TABLE InboxProbe (Id INTEGER PRIMARY KEY)");
    }

    private sealed class TestHost(IServiceProvider services) : IHost
    {
        public IServiceProvider Services { get; } = services;
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void Dispose() => (Services as IDisposable)?.Dispose();
        public ValueTask DisposeAsync() => (Services as IAsyncDisposable)?.DisposeAsync() ?? ValueTask.CompletedTask;
    }
}
