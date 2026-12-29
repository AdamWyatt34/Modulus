using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Modulus.Cli.Handlers;
using Modulus.Messaging.Abstractions;

[assembly: InternalsVisibleTo("Modulus.Cli.Tests")]

namespace Modulus.Cli.Infrastructure;

internal abstract class SchemaMessagingContext(OutboxConnection connection) : DbContext
{
    internal string Schema { get; } = connection.Schema!;

    protected override void OnConfiguring(DbContextOptionsBuilder options)
        => options.UseSqlServer(connection.ConnectionString)
            .ReplaceService<IModelCacheKeyFactory, SchemaModelCacheKeyFactory>();
}

internal sealed class SchemaModelCacheKeyFactory : IModelCacheKeyFactory
{
    public object Create(DbContext context, bool designTime)
        => (context.GetType(), ((SchemaMessagingContext)context).Schema, designTime);
}

internal sealed class SchemaOutboxContext(OutboxConnection connection) : SchemaMessagingContext(connection)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
        => modelBuilder.Entity<OutboxMessage>().ToTable("OutboxMessages", Schema);
}

internal sealed class SchemaInboxContext(OutboxConnection connection) : SchemaMessagingContext(connection)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<InboxMessage>().ToTable("InboxMessages", Schema);
        modelBuilder.Entity<InboxMessageConsumer>().ToTable("InboxMessageConsumers", Schema)
            .HasKey(row => new { row.InboxMessageId, row.Name });
    }
}
