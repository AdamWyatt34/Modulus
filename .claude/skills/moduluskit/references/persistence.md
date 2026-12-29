# Entities, contexts and migrations

- [An aggregate](#an-aggregate)
- [Repositories](#repositories)
- [Typed IDs](#typed-ids)
- [Entity configuration](#entity-configuration)
- [The read side](#the-read-side)
- [Saving](#saving)
- [Migrations](#migrations)

Each module has a write context (`OrdersDbContext`), a read-only context (`OrdersReadOnlyDbContext`) and its own schema (`orders`). All modules share one database and one connection string, `ConnectionStrings:Default`. The scaffold uses SQL Server.

## An aggregate

```csharp
// src/Modules/Orders/src/Orders.Domain/Entities/Order.cs
using Modulus.Mediator.Abstractions;
using Shop.BuildingBlocks.Domain.Entities;
using Shop.Orders.Domain.DomainEvents;

namespace Shop.Orders.Domain.Entities;

public class Order : AggregateRoot<Guid>, IAuditable
{
    public Guid CustomerId { get; private set; }
    public decimal Total { get; private set; }
    public bool IsCancelled { get; private set; }

    public DateTime CreatedAtUtc { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }

    private Order() { }

    public static Order Create(Guid id, Guid customerId, decimal total)
        => new() { Id = id, CustomerId = customerId, Total = total };

    public Result Cancel()
    {
        if (IsCancelled)
            return Error.Conflict("Order.AlreadyCancelled", "The order is already cancelled.");

        IsCancelled = true;
        RaiseDomainEvent(new OrderCancelled(Id));

        return Result.Success();
    }
}
```

- State changes go through methods. MOD005 flags public setters, and the two `IAuditable` properties are the exception: an interceptor sets them on save.
- Keep EF Core and serialization attributes out of the Domain project. MOD004 flags them. Mapping belongs in the entity configuration.
- Refer to another module's entity by ID only. Do not add a navigation property or a foreign key to another module's table.
- `ValueObject` in `BuildingBlocks.Domain/ValueObjects` is the base class for values compared by content.

## Repositories

`add-entity --aggregate` creates `IOrderRepository` in Domain and `OrderRepository : EfRepository<Order, Guid>` in Infrastructure, with `GetByIdAsync`, `ListAllAsync`, `AddAsync`, `Update` and `Remove`. It does not register the pair. Add this line to `ConfigureServices` in `OrdersModule.cs`, with `using Shop.Orders.Domain.Repositories;` and `using Shop.Orders.Infrastructure.Persistence.Repositories;`:

```csharp
services.AddScoped<IOrderRepository, OrderRepository>();
```

When a handler needs a different lookup, add a method that names the intent to the interface, such as `GetWithLinesAsync`, and implement it in the repository. `ListAllAsync` loads the whole table.

## Typed IDs

`modulus add-entity Customer --module Orders --aggregate --id-type CustomerId` creates the ID type if it is missing, and maps it in the entity configuration:

```csharp
public sealed record CustomerId(Guid Value) : StronglyTypedId<CustomerId>(Value)
{
    public static CustomerId New() => new(Guid.NewGuid());
}
```

This base class comes from `BuildingBlocks.Domain/Identifiers`. It has no JSON or route conversion, so expose `id.Value` in DTOs and endpoints.

For an ID that converts by itself, use the source-generated form from `Modulus.Mediator.Abstractions` instead:

```csharp
[StronglyTypedId]
public readonly partial record struct CustomerId;
```

The default backing type is `Guid`; `int`, `long` and `string` work through `[StronglyTypedId(typeof(int))]`. The generator adds `Value`, `Empty`, `New()` (Guid only), `Parse`, `TryParse` and JSON conversion. The type binds straight from a route. It must be a top-level `partial record struct`.

EF Core needs a value conversion. The generator writes a converter only where the project references EF Core, and the Domain project does not. Keep the mapping in the entity configuration, which is the same for both forms:

```csharp
builder.Property(c => c.Id).HasConversion(id => id.Value, value => new CustomerId(value));
```

## Entity configuration

Put one `IEntityTypeConfiguration<T>` per entity in `Persistence/Configurations/`. Both contexts pick it up from the assembly, so no `DbSet` is needed.

```csharp
// src/Modules/Orders/src/Orders.Infrastructure/Persistence/Configurations/OrderConfiguration.cs
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Shop.Orders.Domain.Entities;

namespace Shop.Orders.Infrastructure.Persistence.Configurations;

public class OrderConfiguration : IEntityTypeConfiguration<Order>
{
    public void Configure(EntityTypeBuilder<Order> builder)
    {
        builder.ToTable("Orders");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Total).HasPrecision(18, 2);
        builder.HasIndex(e => e.CustomerId);
    }
}
```

- Without `ToTable`, the table takes the class name, `Order`, because there is no `DbSet`. Decide before the first migration.
- The CLI's version limits `string` to 200 characters and leaves other types at EF Core's defaults, so set the lengths and precision the data needs.
- The 5.0.0 CLI calls `IsRequired()` on nullable properties too, such as `Email:string?`. Remove the call there, or the column is created as `NOT NULL`.

### Dates

SQL Server does not store that a `DateTime` is UTC. `UtcDateTimeConverter` in `BuildingBlocks.Infrastructure/Persistence` marks every `DateTime` as UTC when it is read, so the API returns it with a `Z`. Save UTC values, and use `DateOnly` for calendar dates such as a birthday.

If that file is missing, the solution was created by 5.0.0 or earlier, and clients read its dates as local time. [Add the converter](upgrading.md#fixes-to-copy-into-an-older-solution).

## The read side

Queries read through `IQueryDb`, which tracks nothing. Add each entity in two places:

```csharp
// src/Modules/Orders/src/Orders.Application/Data/IQueryDb.cs
using Shop.Orders.Domain.Entities;

namespace Shop.Orders.Application.Data;

public interface IQueryDb
{
    IQueryable<Order> Orders { get; }
}
```

```csharp
// in OrdersReadOnlyDbContext
public IQueryable<Order> Orders => Set<Order>();
```

`FirstOrDefaultAsync`, `ToListAsync` and `AsAsyncEnumerable` are EF Core extension methods, and the generated Application project does not reference EF Core. Add this to `Orders.Application.csproj` before the first asynchronous query. The version is already pinned.

```xml
<PackageReference Include="Microsoft.EntityFrameworkCore" />
```

Project to a DTO with `Select`. Do not return entities from a query.

## Saving

| Where the code runs | Who saves |
|---|---|
| Command handler | `UnitOfWorkBehavior`, after success. It picks the context by the assembly the command is in |
| Domain event handler | Nobody, except that queued outbox events are saved |
| Integration event handler | You |
| Background service | You, in a scope you create |

`IUnitOfWork` is registered per module under a key, so a constructor that asks for a plain `IUnitOfWork` fails to resolve. In Infrastructure, inject the module's context.

A command changes one module's data. To change another module, publish an event and let that module react.

## Migrations

```powershell
modulus add-migration AddOrders --module Orders
```

This runs `dotnet ef migrations add` for the write context, so it needs the `dotnet-ef` tool (`dotnet tool install --global dotnet-ef`) and a solution that builds. It never contacts the database. Do not create migrations for the read-only context.

Every module's first migration also creates that module's outbox and inbox tables. Read the generated file before you commit it, and check for unintended drops.

To apply migrations from the command line:

```powershell
dotnet ef database update --project src/Modules/Orders/src/Orders.Infrastructure --startup-project src/Shop.WebApi --context OrdersDbContext
```

To apply them when the host starts, add this to `Program.cs` between `builder.Build()` and `app.Run()`, with `using Microsoft.EntityFrameworkCore;` and `using Shop.Orders.Infrastructure.Persistence;` at the top:

```csharp
if (!ModuleOpenApiExtensions.IsGeneratingDocuments)
{
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<OrdersDbContext>().Database.MigrateAsync();
}
```

Without the guard, `dotnet build` tries to reach the database. With several instances, prefer a deployment step that runs migrations once.
