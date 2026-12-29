# Testing

- [Test projects](#test-projects)
- [Handlers](#handlers)
- [Events within a test](#events-within-a-test)
- [Endpoints](#endpoints)
- [Architecture](#architecture)

The scaffold uses xUnit and Shouldly.

## Test projects

| Project | Contains | Needs Docker |
|---|---|---|
| `Orders.Tests.Unit` | Domain, handler and validator tests. References Domain and Application | No |
| `Orders.Tests.Integration` | HTTP tests against the real host with SQL Server in a container. Includes `ModulusKit.Testing` | Yes, for classes that inherit `OrdersIntegrationTestBase` |
| `Orders.Tests.Architecture` | Layer and module boundary tests | No |

```powershell
dotnet test src/Modules/Orders/tests/Orders.Tests.Unit
dotnet test --filter "FullyQualifiedName!~Tests.Integration"
```

`add-query`, and `add-command` with a result type, create a test that expects `NotImplementedException`. Replace it when you write the handler. **A command without a result type is different:** its generated handler returns success and its test passes, so nothing shows that it is unfinished.

The solution also has `tests/Shop.Tests.{Architecture,Integration,Common}`, which start without tests. Put tests that cover several modules there.

## Handlers

Call the handler directly with hand-written fakes. The mediator and its behaviors are not involved, so nothing is validated or saved.

```csharp
// src/Modules/Orders/tests/Orders.Tests.Unit/Commands/PlaceOrderHandlerTests.cs
using Modulus.Messaging.Abstractions;
using Shop.Orders.Application.Commands.PlaceOrder;
using Shop.Orders.Domain.Entities;
using Shop.Orders.Domain.Repositories;
using Shop.Orders.Integration.IntegrationEvents;
using Shouldly;
using Xunit;

namespace Shop.Orders.Tests.Unit.Commands;

public class PlaceOrderHandlerTests
{
    [Fact]
    public async Task Handle_should_add_the_order_and_queue_the_event()
    {
        var orders = new FakeOrderRepository();
        var outbox = new FakeOutbox<PlaceOrderHandler>();
        var handler = new PlaceOrderHandler(orders, outbox);

        var result = await handler.Handle(new PlaceOrder(Guid.NewGuid(), 42m));

        result.IsSuccess.ShouldBeTrue();
        orders.Items.ShouldHaveSingleItem().Id.ShouldBe(result.Value);
        outbox.Events.ShouldHaveSingleItem().ShouldBeOfType<OrderPlaced>().OrderId.ShouldBe(result.Value);
    }

    [Fact]
    public void Validator_should_reject_a_total_of_zero()
    {
        var result = new PlaceOrderValidator().Validate(new PlaceOrder(Guid.NewGuid(), 0m));

        result.IsValid.ShouldBeFalse();
    }

    private sealed class FakeOutbox<TPublisher> : IModuleOutbox<TPublisher>
    {
        public List<IIntegrationEvent> Events { get; } = [];

        public void Add(IIntegrationEvent @event) => Events.Add(@event);

        public void Add(IIntegrationEvent @event, DateTimeOffset enqueueAtUtc) => Events.Add(@event);
    }

    private sealed class FakeOrderRepository : IOrderRepository
    {
        public List<Order> Items { get; } = [];

        public Task<Order?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
            => Task.FromResult(Items.SingleOrDefault(order => order.Id == id));

        public Task<IReadOnlyList<Order>> ListAllAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<Order>>(Items);

        public Task AddAsync(Order entity, CancellationToken cancellationToken = default)
        {
            Items.Add(entity);
            return Task.CompletedTask;
        }

        public void Update(Order entity) { }

        public void Remove(Order entity) => Items.Remove(entity);
    }
}
```

A query handler that uses `FirstOrDefaultAsync` or `ToListAsync` cannot run against `list.AsQueryable()`. Test it with the read-only context and the EF Core in-memory provider. The integration project already references both:

```csharp
// src/Modules/Orders/tests/Orders.Tests.Integration/GetOrderByIdHandlerTests.cs
using Microsoft.EntityFrameworkCore;
using Modulus.Mediator.Abstractions;
using Shop.Orders.Application.Queries.GetOrderById;
using Shop.Orders.Domain.Entities;
using Shop.Orders.Infrastructure.Persistence;
using Shouldly;
using Xunit;

namespace Shop.Orders.Tests.Integration;

public class GetOrderByIdHandlerTests
{
    [Fact]
    public async Task Handle_should_return_the_order()
    {
        await using var db = CreateDb();
        var order = Order.Create(Guid.NewGuid(), Guid.NewGuid(), 42m);
        db.Add(order);
        await db.SaveChangesAsync();

        var result = await new GetOrderByIdHandler(db).Handle(new GetOrderById(order.Id));

        result.Value.Total.ShouldBe(42m);
    }

    [Fact]
    public async Task Handle_should_return_not_found()
    {
        await using var db = CreateDb();

        var result = await new GetOrderByIdHandler(db).Handle(new GetOrderById(Guid.NewGuid()));

        result.Errors[0].Type.ShouldBe(ErrorType.NotFound);
    }

    private static OrdersReadOnlyDbContext CreateDb()
        => new(new DbContextOptionsBuilder<OrdersReadOnlyDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);
}
```

Move the generated query test there too, or delete it.

## Events within a test

`ModulusKit.Testing` runs the real outbox, consumer pipeline and retries against an in-process transport that records what it carries. This test needs no Docker:

```csharp
// src/Modules/Loyalty/tests/Loyalty.Tests.Integration/OrderPlacedHandlerTests.cs
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Modulus.Mediator;
using Modulus.Messaging;
using Modulus.Messaging.Abstractions;
using Modulus.Testing;
using Shop.Loyalty.Domain.Entities;
using Shop.Loyalty.Infrastructure.IntegrationEventHandlers;
using Shop.Loyalty.Infrastructure.Persistence;
using Shop.Orders.Integration.IntegrationEvents;
using Shouldly;
using Xunit;

namespace Shop.Loyalty.Tests.Integration;

public class OrderPlacedHandlerTests
{
    [Fact]
    public async Task Event_should_award_points_once()
    {
        var connectionString = $"Data Source={Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var keepAlive = new SqliteConnection(connectionString);
        await keepAlive.OpenAsync();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddModulusMediator();
        services.AddDbContext<LoyaltyDbContext>(options => options.UseSqlite(connectionString));
        services.AddModulusOutbox<LoyaltyDbContext>();
        services.AddModulusInbox<LoyaltyDbContext>();
        services.AddModulusMessaging(options =>
        {
            options.Transport = Transport.InMemory;
            options.Assemblies.Add(typeof(OrderPlacedHandler).Assembly);
            options.Assemblies.Add(typeof(OrderPlaced).Assembly);
        });
        services.AddModulusTestTransport();

        await using (var setup = services.BuildServiceProvider())
        await using (var scope = setup.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<LoyaltyDbContext>().Database.EnsureCreatedAsync();

        await using var harness = await ModulusMessagingTestHarness.StartAsync(services);
        await using var test = harness.Provider.CreateAsyncScope();
        var bus = test.ServiceProvider.GetRequiredService<IMessageBus>();
        var orderPlaced = new OrderPlaced(Guid.NewGuid(), Guid.NewGuid(), 42m);

        await bus.Publish(orderPlaced);

        await TestWait.WaitForConditionAsync(() => harness.Provider.HasHandlerProcessedAsync<LoyaltyDbContext>(
            orderPlaced.EventId, typeof(OrderPlacedHandler).FullName!));

        var db = test.ServiceProvider.GetRequiredService<LoyaltyDbContext>();
        await new OrderPlacedHandler(db).Handle(orderPlaced);

        (await db.Set<PointsEntry>().SingleAsync()).Points.ShouldBe(42);
    }
}
```

Pass `UseSqlite` a connection string, not an open connection. The outbox, the consumer and the test use the database at the same time, and `SqliteConnection` is not thread-safe, so sharing one makes the test fail now and then. The connection the test holds open only keeps the in-memory database alive.

The direct call to `Handle` at the end stands for a repeat that the inbox did not catch.

The test registers one module, so it must list the event's assembly itself. In the full host the publishing module does that. Without it, the consumer logs `unknown or disallowed type` and drops the event.

The project needs `Microsoft.EntityFrameworkCore.Sqlite`, and a version for it in `Directory.Packages.props` that matches the other EF Core pins. The inbox relies on real primary keys, which the EF Core in-memory provider does not enforce.

- `AddModulusTestTransport()` must come after `AddModulusMessaging`.
- `harness.Transport` has `Published`, `DeadLettered`, `PublishedEventsOf<T>()`, `DeadLetteredEventsOf<T>()` and `PublishFailure`, which makes publishing throw.
- `GetOutboxMessagesAsync<OrdersDbContext>()`, `GetPendingOutboxMessagesAsync<...>()`, `GetDeadLetteredOutboxMessagesAsync<...>()`, `WaitForOutboxDrainAsync<...>()`, `GetInboxMessagesAsync<...>()` and `HasHandlerProcessedAsync<...>()` are extension methods on the service provider. Without a type argument they read the shared tables, which scaffolds do not have.
- Wait with `TestWait.WaitForConditionAsync`, not `Task.Delay`.

## Endpoints

Classes that inherit `OrdersIntegrationTestBase` get a `Client` for the real host and a SQL Server container. The database starts empty, so create the schema before a test that reads or writes:

```csharp
// src/Modules/Orders/tests/Orders.Tests.Integration/PlaceOrderEndpointTests.cs
using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shop.Orders.Application.Queries.GetOrderById;
using Shop.Orders.Infrastructure.Persistence;
using Shouldly;
using Xunit;

namespace Shop.Orders.Tests.Integration;

public class PlaceOrderEndpointTests : OrdersIntegrationTestBase
{
    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();

        await using var scope = Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<OrdersDbContext>().Database.MigrateAsync();
    }

    [Fact]
    public async Task Placed_order_can_be_read_back()
    {
        var created = await Client.PostAsJsonAsync("/api/orders", new { CustomerId = Guid.NewGuid(), Total = 42m });
        created.StatusCode.ShouldBe(HttpStatusCode.Created);
        var id = await created.Content.ReadFromJsonAsync<Guid>();

        var order = await Client.GetFromJsonAsync<OrderDto>($"/api/orders/{id}");

        order!.Total.ShouldBe(42m);
    }

    [Fact]
    public async Task Page_zero_returns_400()
    {
        var response = await Client.GetAsync("/api/orders?page=0");

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Invalid_order_returns_400()
    {
        var response = await Client.PostAsJsonAsync("/api/orders", new { CustomerId = Guid.NewGuid(), Total = 0m });

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }
}
```

With messaging turned on, the host also needs a broker. Switch these tests to the in-memory transport in `OrdersIntegrationTestBase`, above the `ConfigureAppConfiguration` call:

```csharp
builder.UseSetting("Messaging:Transport", "InMemory");
```

Values added in `ConfigureAppConfiguration` arrive after `Program.cs` has read the messaging settings, so they have no effect on them.

With messaging on, the host also polls the outbox of every module. Modules the test did not migrate fill the log with `Invalid object name 'loyalty.OutboxMessages'`. The tests still pass. Migrate those contexts too if you need a clean log.

## Architecture

`LayerDependencyTests` checks each module's layers and that it references other modules only through `Integration`. When one fails, fix the dependency. Do not relax the test.
