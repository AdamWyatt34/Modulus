# Integration events

- [How it fits together](#how-it-fits-together)
- [Turn messaging on](#turn-messaging-on)
- [Publish](#publish)
- [Consume](#consume)
- [What is guaranteed](#what-is-guaranteed)
- [Changing an event](#changing-an-event)
- [Settings](#settings)
- [Brokers](#brokers)
- [Failed messages](#failed-messages)
- [Clean-up and monitoring](#clean-up-and-monitoring)
- [Workflows across modules](#workflows-across-modules)

## How it fits together

1. A command handler queues an event with `IModuleOutbox<T>`. The row is saved in the module's own `OutboxMessages` table with the business data.
2. A background service in the host reads every module's outbox and publishes to the broker. A commit wakes it at once. Polling every 5 seconds is the fallback.
3. The host receives the event and runs every handler for it. Each handler's completion is recorded in its own module's inbox tables.

Every instance of the host runs the background service. Rows are claimed before they are sent, so running several instances is safe.

`<Module>Module.cs` already registers both sides:

```csharp
services.AddModulusOutbox<OrdersDbContext>(global::Shop.Orders.Application.AssemblyReference.Assembly, global::Shop.Orders.Integration.AssemblyReference.Assembly);
services.AddModulusInbox<OrdersDbContext>(global::Shop.Orders.Application.AssemblyReference.Assembly);
```

Pass every assembly that publishes events, declares them (outbox) or handles them (inbox). The context's own assembly is included automatically. An assembly can belong to one module only.

The overloads without a type argument, `AddModulusOutbox(o => ...)` and `AddModulusInbox(o => ...)`, set up one shared table for the whole host. They are for hosts without modules. Do not add them to a scaffolded solution.

## Turn messaging on

The scaffold leaves messaging off. In `src/Shop.WebApi`:

1. Reference the broker package in `Shop.WebApi.csproj`. The version is already pinned. The in-memory transport needs no package.

   ```xml
   <PackageReference Include="ModulusKit.Messaging.RabbitMq" />
   ```

2. Add `using Modulus.Messaging;`, `using Modulus.Messaging.RabbitMq;`, `using Modulus.Messaging.HealthChecks;` and `using Microsoft.EntityFrameworkCore;` to `Program.cs`.
3. Register it above the `if (ModuleOpenApiExtensions.IsGeneratingDocuments)` block that removes hosted services:

   ```csharp
   builder.Services.AddModulusRabbitMqTransport();
   builder.Services.AddModulusMessaging(builder.Configuration, options =>
   {
       options.Assemblies.Add(Shop.Loyalty.Infrastructure.AssemblyReference.Assembly);

       if (string.IsNullOrEmpty(options.ConnectionString))
           options.ConnectionString = builder.Configuration.GetConnectionString("messaging");

       if (ModuleOpenApiExtensions.IsGeneratingDocuments || EF.IsDesignTime)
           options.Transport = Transport.InMemory;
   });
   builder.Services.AddHealthChecks().AddModulusMessaging();
   ```

4. Create and apply migrations for every module, so that the outbox and inbox tables exist.
5. Set the broker's address. With `--aspire`, leave `Messaging:ConnectionString` empty in `appsettings.json`, because the AppHost supplies it. Without Aspire, put an address with no credentials there, such as `amqp://localhost:5672`, or `modulus doctor` warns. Supply the real one through user secrets or the environment variable `Messaging__ConnectionString`.

`options.Assemblies` lists the **Infrastructure assembly of each module that has consumers**. If a module is missing from the list, its handlers never run and nothing reports an error. Add a line whenever a module gets its first consumer.

The last `if` matters, because the build and `dotnet ef` both start the host with no broker. The `EF.IsDesignTime` part is needed only on ModulusKit 5.0.0 and earlier, where `modulus add-migration` otherwise fails with `ConnectionString is required for RabbitMQ transport` when the connection string is empty.

A host that consumes an event without containing the module that publishes it must also add that event's `Integration` assembly to `options.Assemblies`. Otherwise it logs `unknown or disallowed type` and drops the event.

## Publish

```csharp
// src/Modules/Orders/src/Orders.Integration/IntegrationEvents/OrderPlaced.cs
using Modulus.Messaging.Abstractions;

namespace Shop.Orders.Integration.IntegrationEvents;

public sealed record OrderPlaced(Guid OrderId, Guid CustomerId, decimal Total) : IntegrationEvent;
```

Inject `IModuleOutbox<TheClassThatPublishes>` and call `Add`. The [command example](application.md#a-command) shows the whole handler. `TheClassThatPublishes` tells the library which module's table to use. It is never the event type.

- `Add` only stages the row. A command handler needs nothing more. Anywhere else, call `SaveChangesAsync` on the module's context afterwards.
- `outbox.Add(@event, DateTimeOffset.UtcNow.AddDays(3))` holds the event until then.
- Put IDs and the facts consumers need in the event. Do not put entities or another module's types in it.
- `IMessageBus.Publish` skips the outbox and sends immediately. Use it only for events that may be lost, and never for one that announces saved data.

## Consume

`modulus add-consumer OrderPlaced --module Loyalty` creates the handler and adds the reference to `Orders.Integration`. This version awards points once per order:

```csharp
// src/Modules/Loyalty/src/Loyalty.Domain/Entities/PointsEntry.cs
using Shop.BuildingBlocks.Domain.Entities;

namespace Shop.Loyalty.Domain.Entities;

public class PointsEntry : Entity<Guid>
{
    public Guid CustomerId { get; private set; }
    public int Points { get; private set; }

    private PointsEntry() { }

    public static PointsEntry ForOrder(Guid orderId, Guid customerId, decimal total)
        => new() { Id = orderId, CustomerId = customerId, Points = (int)total };
}
```

```csharp
// src/Modules/Loyalty/src/Loyalty.Infrastructure/Persistence/Configurations/PointsEntryConfiguration.cs
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Shop.Loyalty.Domain.Entities;

namespace Shop.Loyalty.Infrastructure.Persistence.Configurations;

public class PointsEntryConfiguration : IEntityTypeConfiguration<PointsEntry>
{
    public void Configure(EntityTypeBuilder<PointsEntry> builder)
    {
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).ValueGeneratedNever();
    }
}
```

```csharp
// src/Modules/Loyalty/src/Loyalty.Infrastructure/IntegrationEventHandlers/OrderPlacedHandler.cs
using Microsoft.EntityFrameworkCore;
using Modulus.Messaging.Abstractions;
using Shop.Loyalty.Domain.Entities;
using Shop.Loyalty.Infrastructure.Persistence;
using Shop.Orders.Integration.IntegrationEvents;

namespace Shop.Loyalty.Infrastructure.IntegrationEventHandlers;

public sealed class OrderPlacedHandler(LoyaltyDbContext db) : IIntegrationEventHandler<OrderPlaced>
{
    public async Task Handle(OrderPlaced @event, CancellationToken cancellationToken = default)
    {
        var alreadyAwarded = await db.Set<PointsEntry>()
            .AnyAsync(entry => entry.Id == @event.OrderId, cancellationToken);

        if (alreadyAwarded)
            return;

        db.Add(PointsEntry.ForOrder(@event.OrderId, @event.CustomerId, @event.Total));
        await db.SaveChangesAsync(cancellationToken);
    }
}
```

- The order's ID is the primary key, so a second run changes nothing. Look for a natural key like this before you rely on the inbox alone.
- **Save explicitly.** No behavior saves for you here.
- **Throw to retry.** The handler returns `Task`, not `Result`. An exception triggers a retry, and returning normally marks the event as handled. If the handler sends a command through `IMediator`, throw when the result failed, or the failure is lost.
- To publish a follow-up event, inject `IModuleOutbox<OrderPlacedHandler>`, call `Add` before `SaveChangesAsync`, and both are saved together.
- Several handlers can consume the same event, in one module or many. Each one is tracked separately, so a retry skips those that finished.
- Keep handlers shorter than `ConsumerReservationTimeout` (5 minutes). After that another instance may start the same work.

## What is guaranteed

| Situation | Outcome |
|---|---|
| The command fails or the save throws | No event is stored |
| The host stops after the save | The event is sent after a restart, or by another instance |
| The broker is down | The event stays in the outbox and is retried with a growing delay, 5 attempts by default |
| The broker delivers twice | The inbox skips handlers that finished |
| The host stops between a handler's save and the inbox record | The handler runs again |
| Events arrive out of order | Possible. Do not rely on order |

## Changing an event

An event is a contract. Rows already in the outbox and messages already in the broker were written in the old shape, and during a deployment old and new instances run together.

- Adding an optional property is safe. Give it a default value.
- Do not rename or remove a property, or change its type. Add a new event, publish both for a while, then retire the old one.
- Do not rename or move the event's type while events are waiting. The full type name is the message type and the exchange or topic name, and the outbox stores it. Empty the outbox first.

## Settings

`AddModulusMessaging(configuration, ...)` binds the `Messaging` section, then runs the callback.

| Setting | Default | Notes |
|---|---|---|
| `Transport` | `InMemory` | `InMemory`, `RabbitMq`, `AzureServiceBus` |
| `ConnectionString` | none | Required for a broker, unless Azure uses a credential |
| `EndpointName` | host assembly name | Queue or subscription name. Instances of one app share it. Separate apps need different names |
| `PrefetchCount` | 10 | Messages handled at once |
| `AutoProvision` | true | Creates exchanges, queues, topics and subscriptions. Needs manage rights |
| `OutboxPollInterval` | 5 s | Fallback only |
| `OutboxBatchSize` | 100 | 1 to 1000 |
| `OutboxClaimLease` | 5 min | At least 30 s, and longer than the poll interval |
| `RetryPolicy` | 5 attempts | Sending from the outbox |
| `ConsumerRetry` | 5 attempts | Running a handler |
| `ConsumerRetryMode` | `InProcess` | `Broker` waits on the broker and frees the slot |
| `ConsumerReservationTimeout` | 5 min | Must be longer than the slowest handler |
| `Retention.Enabled` | false | See [Clean-up and monitoring](#clean-up-and-monitoring) |

## Brokers

| Transport | Package | Registration | Connection |
|---|---|---|---|
| In-memory | none | none | none |
| RabbitMQ | `ModulusKit.Messaging.RabbitMq` | `AddModulusRabbitMqTransport()` | `amqp://user:password@host:5672/vhost` |
| Azure Service Bus | `ModulusKit.Messaging.AzureServiceBus` | `AddModulusAzureServiceBusTransport()` | Connection string, or `FullyQualifiedNamespace` with `options.Credential` |

The in-memory transport works within one process, loses undelivered messages on restart and drops failed ones. Use it for development and tests. Azure Service Bus needs the Standard or Premium tier.

## Failed messages

There are two places to look.

**The outbox** holds events that could not be sent. The commands read `ConnectionStrings:Default` from `./appsettings.json`, or take `--config` or `--connection-string`. Always pass the module's schema.

```powershell
modulus outbox list-failed --schema orders
modulus outbox retry <messageId> --schema orders
modulus outbox purge <messageId> --schema orders
```

**The broker's dead-letter queue** holds events whose handler kept failing. Fix and deploy the handler, then replay:

```powershell
modulus dlq list --transport RabbitMq --endpoint shop.webapi
modulus dlq replay --transport RabbitMq --endpoint shop.webapi --message-id <eventId>
```

Azure Service Bus also needs `--event` with the full type name, such as `Shop.Orders.Integration.IntegrationEvents.OrderPlaced`. On RabbitMQ, `list` takes messages off the queue and puts them back, which changes their order.

`purge` and `replay` change production data. Ask before you run them outside a development environment.

## Clean-up and monitoring

- Sent outbox rows and inbox records stay forever unless `Retention.Enabled` is true. The defaults keep 7 days. Never keep inbox records for less time than a message can be redelivered or replayed.
- `AddHealthChecks().AddModulusMessaging()` adds a broker check and a backlog check, both tagged `ready`. The backlog check reports degraded at 100 waiting events and unhealthy at 1000.
- For OpenTelemetry, add the sources `Modulus.Mediator`, `Modulus.Messaging` and `Modulus.Messaging.Outbox`, and the meters `Modulus.Mediator` and `Modulus.Messaging`.

## Workflows across modules

For a process with several steps, such as reserving stock, taking payment and confirming, keep a state entity in the module that owns the process. Write one consumer per event. Each loads the state, checks that the step is still valid, changes it, queues the next event with `IModuleOutbox<T>` and saves once. The [saga recipe](https://adamwyatt34.github.io/Modulus/recipes/sagas) has a full example with compensation.
