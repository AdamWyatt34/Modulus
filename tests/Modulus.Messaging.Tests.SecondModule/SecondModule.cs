using Microsoft.EntityFrameworkCore;
using Modulus.Messaging.Abstractions;

namespace Modulus.Messaging.Tests.SecondModule;

public sealed record Shipment : IntegrationEvent;

public sealed class ShippingContext(DbContextOptions<ShippingContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<OutboxMessage>();
        modelBuilder.Entity<InboxMessage>();
        modelBuilder.Entity<InboxMessageConsumer>().HasKey(row => new { row.InboxMessageId, row.Name });
    }
}

public sealed class ShippingHandler : IIntegrationEventHandler<Shipment>
{
    public int Calls { get; private set; }
    public bool Fail { get; set; }

    public Task Handle(Shipment @event, CancellationToken cancellationToken = default)
    {
        Calls++;
        if (Fail)
            throw new InvalidOperationException("Shipping unavailable");
        return Task.CompletedTask;
    }
}
