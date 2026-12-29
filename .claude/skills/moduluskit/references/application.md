# Commands, queries and endpoints

- [Which type to use](#which-type-to-use)
- [Result and Error](#result-and-error)
- [A command](#a-command)
- [A query](#a-query)
- [A list](#a-list)
- [Endpoints](#endpoints)
- [Domain events](#domain-events)
- [Streams](#streams)
- [Pipeline behaviors](#pipeline-behaviors)

## Which type to use

| Need | Contract | Handler | Dispatch |
|---|---|---|---|
| Change state | `ICommand` | `ICommandHandler<TCommand>` returns `Task<Result>` | `mediator.Send` |
| Change state, return a value | `ICommand<T>` | `ICommandHandler<TCommand, T>` returns `Task<Result<T>>` | `mediator.Send` |
| Read | `IQuery<T>` | `IQueryHandler<TQuery, T>` returns `Task<Result<T>>` | `mediator.Query` |
| Read many rows lazily | `IStreamQuery<T>` | `IStreamQueryHandler<TQuery, T>` returns `IAsyncEnumerable<T>` | `mediator.Stream` |
| React inside the module | `IDomainEvent` | `IDomainEventHandler<TEvent>` returns `Task` | raised by an aggregate |
| React in another module | `IntegrationEvent` | `IIntegrationEventHandler<TEvent>` returns `Task` | [outbox](messaging.md) |

All but the last come from `Modulus.Mediator.Abstractions`. Names carry no `Command` or `Query` suffix: the command is `PlaceOrder`, its handler `PlaceOrderHandler`.

## Result and Error

```csharp
return Result.Success();                                  // Result
return order.Id;                                          // converts to Result<Guid>
return Error.NotFound("Order.NotFound", "No such order."); // converts to Result or Result<T>
return Result<Guid>.Failure(error1, error2);              // several errors
```

`ApiResults.Problem` turns the first error into a response:

| Factory | Status |
|---|---|
| `Error.Validation(code, description)` | 400 |
| `Error.Unauthorized(code, description)` | 401 |
| `Error.Forbidden(code, description)` | 403 |
| `Error.NotFound(code, description)` | 404 |
| `Error.Conflict(code, description)` | 409 |
| `Error.Failure(code, description)` | 500 |

Read `result.IsSuccess`, `result.Errors` and `result.Value`. `Value` throws on a failed result. To chain steps without `if` blocks, use `Map`, `Bind`, `Ensure`, `Tap`, `Match` and their `Async` forms. They also work on a `Task<Result<T>>`.

## A command

```csharp
// src/Modules/Orders/src/Orders.Application/Commands/PlaceOrder/PlaceOrder.cs
using Modulus.Mediator.Abstractions;

namespace Shop.Orders.Application.Commands.PlaceOrder;

public sealed record PlaceOrder(Guid CustomerId, decimal Total) : ICommand<Guid>;
```

```csharp
// src/Modules/Orders/src/Orders.Application/Commands/PlaceOrder/PlaceOrderValidator.cs
using FluentValidation;

namespace Shop.Orders.Application.Commands.PlaceOrder;

public sealed class PlaceOrderValidator : AbstractValidator<PlaceOrder>
{
    public PlaceOrderValidator()
    {
        RuleFor(x => x.CustomerId).NotEmpty();
        RuleFor(x => x.Total).GreaterThan(0);
    }
}
```

```csharp
// src/Modules/Orders/src/Orders.Application/Commands/PlaceOrder/PlaceOrderHandler.cs
using Modulus.Mediator.Abstractions;
using Modulus.Messaging.Abstractions;
using Shop.Orders.Domain.Entities;
using Shop.Orders.Domain.Repositories;
using Shop.Orders.Integration.IntegrationEvents;

namespace Shop.Orders.Application.Commands.PlaceOrder;

public sealed class PlaceOrderHandler(
    IOrderRepository orders,
    IModuleOutbox<PlaceOrderHandler> outbox) : ICommandHandler<PlaceOrder, Guid>
{
    public async Task<Result<Guid>> Handle(PlaceOrder command, CancellationToken cancellationToken = default)
    {
        var order = Order.Create(Guid.NewGuid(), command.CustomerId, command.Total);

        await orders.AddAsync(order, cancellationToken);
        outbox.Add(new OrderPlaced(order.Id, order.CustomerId, order.Total));

        return order.Id;
    }
}
```

The order and the event are saved together after `Handle` returns. If validation fails, the handler never runs and the caller gets 400. Validators check the shape of the input. Checks that need the database belong in the handler.

Queued events stay in the module's outbox table until the host has messaging turned on. If it is off, follow [Turn messaging on](messaging.md#turn-messaging-on) first: switching it on later sends everything that has piled up.

A command with no return value loads, changes and returns:

```csharp
// src/Modules/Orders/src/Orders.Application/Commands/CancelOrder/CancelOrder.cs
using Modulus.Mediator.Abstractions;

namespace Shop.Orders.Application.Commands.CancelOrder;

public sealed record CancelOrder(Guid OrderId) : ICommand;
```

```csharp
// src/Modules/Orders/src/Orders.Application/Commands/CancelOrder/CancelOrderHandler.cs
using Modulus.Mediator.Abstractions;
using Shop.Orders.Domain.Repositories;

namespace Shop.Orders.Application.Commands.CancelOrder;

public sealed class CancelOrderHandler(IOrderRepository orders) : ICommandHandler<CancelOrder>
{
    public async Task<Result> Handle(CancelOrder command, CancellationToken cancellationToken = default)
    {
        var order = await orders.GetByIdAsync(command.OrderId, cancellationToken);

        return order is null
            ? Error.NotFound("Order.NotFound", $"Order {command.OrderId} was not found.")
            : order.Cancel();
    }
}
```

`GetByIdAsync` returns a tracked entity, so there is no need to call `Update`.

## A query

`add-query` does not create the result type. Write the DTO yourself.

```csharp
// src/Modules/Orders/src/Orders.Application/Queries/GetOrderById/GetOrderById.cs
using Modulus.Mediator.Abstractions;

namespace Shop.Orders.Application.Queries.GetOrderById;

public sealed record GetOrderById(Guid Id) : IQuery<OrderDto>;
```

```csharp
// src/Modules/Orders/src/Orders.Application/Queries/GetOrderById/OrderDto.cs
namespace Shop.Orders.Application.Queries.GetOrderById;

public sealed record OrderDto(Guid Id, Guid CustomerId, decimal Total);
```

```csharp
// src/Modules/Orders/src/Orders.Application/Queries/GetOrderById/GetOrderByIdHandler.cs
using Microsoft.EntityFrameworkCore;
using Modulus.Mediator.Abstractions;
using Shop.Orders.Application.Data;

namespace Shop.Orders.Application.Queries.GetOrderById;

public sealed class GetOrderByIdHandler(IQueryDb db) : IQueryHandler<GetOrderById, OrderDto>
{
    public async Task<Result<OrderDto>> Handle(GetOrderById query, CancellationToken cancellationToken = default)
    {
        var order = await db.Orders
            .Where(o => o.Id == query.Id)
            .Select(o => new OrderDto(o.Id, o.CustomerId, o.Total))
            .FirstOrDefaultAsync(cancellationToken);

        if (order is null)
            return Error.NotFound("Order.NotFound", $"Order {query.Id} was not found.");

        return order;
    }
}
```

`IQueryDb` starts empty. [Persistence](persistence.md#the-read-side) shows how to add `Orders` to it, and the package reference that `FirstOrDefaultAsync` needs.

## A list

`PaginationQuery` and `PagedResult<T>` are in `BuildingBlocks.Application/Pagination`. The base class limits `PageSize` to 100 but accepts any `Page`, so validate it. Queries can have validators too, although `add-query` does not create one.

```csharp
// src/Modules/Orders/src/Orders.Application/Queries/ListOrders/ListOrders.cs
using FluentValidation;
using Modulus.Mediator.Abstractions;
using Shop.BuildingBlocks.Application.Pagination;

namespace Shop.Orders.Application.Queries.ListOrders;

public enum OrderSort { Newest, HighestTotal }

public sealed record OrderSummary(Guid Id, decimal Total, DateTime CreatedAtUtc);

public sealed record ListOrders(OrderSort Sort) : PaginationQuery, IQuery<PagedResult<OrderSummary>>;

public sealed class ListOrdersValidator : AbstractValidator<ListOrders>
{
    public ListOrdersValidator()
    {
        RuleFor(x => x.Page).InclusiveBetween(1, 100_000);
        RuleFor(x => x.Sort).IsInEnum();
    }
}
```

```csharp
// src/Modules/Orders/src/Orders.Application/Queries/ListOrders/ListOrdersHandler.cs
using Microsoft.EntityFrameworkCore;
using Modulus.Mediator.Abstractions;
using Shop.BuildingBlocks.Application.Pagination;
using Shop.Orders.Application.Data;

namespace Shop.Orders.Application.Queries.ListOrders;

public sealed class ListOrdersHandler(IQueryDb db) : IQueryHandler<ListOrders, PagedResult<OrderSummary>>
{
    public async Task<Result<PagedResult<OrderSummary>>> Handle(ListOrders query, CancellationToken cancellationToken = default)
    {
        var sorted = query.Sort == OrderSort.HighestTotal
            ? db.Orders.OrderByDescending(o => o.Total).ThenBy(o => o.Id)
            : db.Orders.OrderByDescending(o => o.CreatedAtUtc).ThenBy(o => o.Id);

        var totalCount = await db.Orders.CountAsync(cancellationToken);
        var items = await sorted
            .Skip((query.Page - 1) * query.PageSize)
            .Take(query.PageSize)
            .Select(o => new OrderSummary(o.Id, o.Total, o.CreatedAtUtc))
            .ToListAsync(cancellationToken);

        return new PagedResult<OrderSummary>(items, query.Page, query.PageSize, totalCount);
    }
}
```

Always finish the sort with a unique column. Otherwise rows with equal values can move between pages.

## Endpoints

```csharp
// src/Modules/Orders/src/Orders.Api/Endpoints/PlaceOrderEndpoint.cs
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Modulus.Mediator.Abstractions;
using Shop.BuildingBlocks.Infrastructure.Endpoints;
using Shop.Orders.Application.Commands.PlaceOrder;

namespace Shop.Orders.Api.Endpoints;

public sealed class PlaceOrderEndpoint : IEndpoint
{
    public void MapEndpoint(IEndpointRouteBuilder app)
    {
        app.MapPost("/", async (PlaceOrder command, IMediator mediator, CancellationToken ct) =>
        {
            var result = await mediator.Send(command, ct);
            return result.Match(
                id => Results.Created($"/api/orders/{id}", id),
                ApiResults.Problem);
        })
        .WithName("PlaceOrder")
        .Produces<Guid>(StatusCodes.Status201Created)
        .ProducesValidationProblem()
        .ProducesProblem(StatusCodes.Status500InternalServerError);
    }
}
```

```csharp
// src/Modules/Orders/src/Orders.Api/Endpoints/GetOrderByIdEndpoint.cs
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Modulus.Mediator.Abstractions;
using Shop.BuildingBlocks.Infrastructure.Endpoints;
using Shop.Orders.Application.Queries.GetOrderById;

namespace Shop.Orders.Api.Endpoints;

public sealed class GetOrderByIdEndpoint : IEndpoint
{
    public void MapEndpoint(IEndpointRouteBuilder app)
    {
        app.MapGet("/{id:guid}", async (Guid id, IMediator mediator, CancellationToken ct) =>
        {
            var result = await mediator.Query(new GetOrderById(id), ct);
            return result.Match(Results.Ok, ApiResults.Problem);
        })
        .WithName("GetOrderById")
        .Produces<OrderDto>()
        .ProducesProblem(StatusCodes.Status404NotFound);
    }
}
```

```csharp
// src/Modules/Orders/src/Orders.Api/Endpoints/CancelOrderEndpoint.cs
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Modulus.Mediator.Abstractions;
using Shop.BuildingBlocks.Infrastructure.Endpoints;
using Shop.Orders.Application.Commands.CancelOrder;

namespace Shop.Orders.Api.Endpoints;

public sealed class CancelOrderEndpoint : IEndpoint
{
    public void MapEndpoint(IEndpointRouteBuilder app)
    {
        app.MapDelete("/{id:guid}", async (Guid id, IMediator mediator, CancellationToken ct) =>
        {
            var result = await mediator.Send(new CancelOrder(id), ct);
            return result.Match(() => Results.NoContent(), ApiResults.Problem);
        })
        .WithName("CancelOrder")
        .Produces(StatusCodes.Status204NoContent)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status409Conflict);
    }
}
```

Query string values bind to parameters of the route delegate. Give them defaults to make them optional:

```csharp
// src/Modules/Orders/src/Orders.Api/Endpoints/ListOrdersEndpoint.cs
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Modulus.Mediator.Abstractions;
using Shop.BuildingBlocks.Application.Pagination;
using Shop.BuildingBlocks.Infrastructure.Endpoints;
using Shop.Orders.Application.Queries.ListOrders;

namespace Shop.Orders.Api.Endpoints;

public sealed class ListOrdersEndpoint : IEndpoint
{
    public void MapEndpoint(IEndpointRouteBuilder app)
    {
        app.MapGet("/", async (
            IMediator mediator,
            CancellationToken ct,
            int page = 1,
            int pageSize = 20,
            OrderSort sort = OrderSort.Newest) =>
        {
            var result = await mediator.Query(new ListOrders(sort) { Page = page, PageSize = pageSize }, ct);
            return result.Match(Results.Ok, ApiResults.Problem);
        })
        .WithName("ListOrders")
        .Produces<PagedResult<OrderSummary>>()
        .ProducesValidationProblem();
    }
}
```

- The module maps every `IEndpoint` class in its Api project. There is nothing to register. The class needs a public constructor without parameters, so take services as parameters of the route delegate.
- Give the endpoint class a different name from its command. A class `PlaceOrder : IEndpoint` hides the command type inside its own file.
- The generated endpoint sends `new PlaceOrder()` with no arguments. Replace that with a bound parameter once the command has properties.
- Names passed to `WithName` must be unique across the whole host. They also name the generated frontend hooks. The CLI copies the class name, so shorten `PlaceOrderEndpoint` to `PlaceOrder`.
- Declare each response with `Produces` and `ProducesProblem`. The OpenAPI contract and the frontend client are built from them.
- Endpoints are public until the team sets up authentication. After a scheme is registered in `Program.cs`, add `.RequireAuthorization()` to the group in `OrdersEndpointRegistration.cs`. Calling it with no scheme fails on the first request.

## Domain events

An aggregate raises them, and `BaseDbContext` publishes them in process after the save succeeds. The [aggregate example](persistence.md#an-aggregate) raises this one:

```csharp
// src/Modules/Orders/src/Orders.Domain/DomainEvents/OrderCancelled.cs
using Shop.BuildingBlocks.Domain.DomainEvents;

namespace Shop.Orders.Domain.DomainEvents;

public sealed record OrderCancelled(Guid OrderId) : DomainEvent;
```

```csharp
// src/Modules/Orders/src/Orders.Application/DomainEventHandlers/OrderCancelledHandler.cs
using Microsoft.Extensions.Logging;
using Modulus.Mediator.Abstractions;
using Shop.Orders.Domain.DomainEvents;

namespace Shop.Orders.Application.DomainEventHandlers;

public sealed class OrderCancelledHandler(ILogger<OrderCancelledHandler> logger) : IDomainEventHandler<OrderCancelled>
{
    public Task Handle(OrderCancelled domainEvent, CancellationToken cancellationToken = default)
    {
        logger.LogInformation("Order {OrderId} was cancelled", domainEvent.OrderId);
        return Task.CompletedTask;
    }
}
```

The business data is already committed when these handlers run:

- An exception in one does not undo the change, although the caller sees a failure.
- Entity changes made in one are not saved unless the handler queues an outbox event or saves the context itself.
- Integration events queued in one are saved in a second commit. A crash between the two loses them. Queue the event in the command handler when it must not be lost.

## Streams

```csharp
// src/Modules/Orders/src/Orders.Application/Queries/ExportOrders/ExportOrders.cs
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Modulus.Mediator.Abstractions;
using Shop.Orders.Application.Data;

namespace Shop.Orders.Application.Queries.ExportOrders;

public sealed record ExportedOrder(Guid Id, decimal Total);

public sealed record ExportOrders(decimal MinimumTotal) : IStreamQuery<ExportedOrder>;

public sealed class ExportOrdersHandler(IQueryDb db) : IStreamQueryHandler<ExportOrders, ExportedOrder>
{
    public async IAsyncEnumerable<ExportedOrder> Handle(
        ExportOrders query,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var rows = db.Orders
            .Where(o => o.Total >= query.MinimumTotal)
            .Select(o => new ExportedOrder(o.Id, o.Total))
            .AsAsyncEnumerable();

        await foreach (var row in rows.WithCancellation(cancellationToken))
            yield return row;
    }
}
```

`mediator.Stream(new ExportOrders(100m), ct)` skips the pipeline. There is no validation, logging or exception handling, and no `Result`.

## Pipeline behaviors

`BuildingBlocks.Application/DependencyInjection/ApplicationServiceExtensions.cs` registers them. The first one registered is the outermost.

| Behavior | Effect |
|---|---|
| `UnhandledExceptionBehavior` | Logs the exception and returns `Error.Failure("UnhandledException", ...)`, which becomes a 500 |
| `LoggingBehavior` | Logs start, duration and error codes |
| `MetricsBehavior` | Records `modulus.mediator.handler.duration` |
| `ValidationBehavior` | Runs the validators and stops on failure |
| `UnitOfWorkBehavior` | Saves the command's module after success |
| `TracingBehavior` | Not registered by default. Adds a span from the `Modulus.Mediator` source |

A custom behavior is an open generic. Register it with `AddPipelineBehavior(typeof(SlowRequestBehavior<,>))`, before `UnitOfWorkBehavior` if it must include the save.

```csharp
// src/BuildingBlocks.Application/Behaviors/SlowRequestBehavior.cs
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Modulus.Mediator.Abstractions;

namespace Shop.BuildingBlocks.Application.Behaviors;

public sealed class SlowRequestBehavior<TRequest, TResponse>(ILogger<SlowRequestBehavior<TRequest, TResponse>> logger)
    : IPipelineBehavior<TRequest, TResponse>
    where TRequest : notnull
{
    public async Task<TResponse> Handle(
        TRequest request,
        RequestHandlerDelegate<TResponse> next,
        CancellationToken cancellationToken)
    {
        var start = Stopwatch.GetTimestamp();
        var response = await next(cancellationToken);

        var elapsed = Stopwatch.GetElapsedTime(start);
        if (elapsed > TimeSpan.FromSeconds(1))
            logger.LogWarning("{Request} took {Elapsed}", typeof(TRequest).Name, elapsed);

        return response;
    }
}
```

To stop the pipeline, return a failed result without calling `next`. To give the handler a different token, for example one with a timeout, pass it to `next`.
