---
name: moduluskit
description: Guides work in .NET solutions built on ModulusKit, the modular monolith packages and the modulus CLI. Use when a repo references ModulusKit.* packages or was created with modulus init, and the task is to add or change a module, entity, command, query, endpoint, integration event, consumer, migration, test or React page, or to configure, upgrade or debug ModulusKit. Also use when creating a new modular monolith with ModulusKit.
---

# ModulusKit

ModulusKit is a set of NuGet packages and a CLI (`modulus`) for .NET modular monoliths. It has its own mediator, its own messaging layer and source generators for registration. It does not use MediatR or MassTransit, and code written for those libraries will not compile here.

This skill describes version **5.0**. The examples use a solution named `Shop` with the modules `Orders` and `Loyalty`.

## Before you change anything

1. Read the `ModulusKit.*` versions in `Directory.Packages.props`. On 4.x, read [upgrading](references/upgrading.md) first: `IModuleOutbox`, `AddModulusOutbox<TContext>` and `AddModulusInbox<TContext>` do not exist there.
2. Run `modulus version`. If the command is missing, run `dotnet tool install --global ModulusKit.Cli`. Keep the CLI on the same version as the packages.
3. Run `modulus list-modules`, `list-entities`, `list-events` and `list-consumers` to see what exists. Each accepts `--json`.
4. Follow the repo's own code when it differs from this skill. Teams change the scaffold.

## Where things live

Project names have no solution prefix (`Orders.Domain`). Namespaces do (`Shop.Orders.Domain`).

```text
src/
  BuildingBlocks.{Domain,Application,Infrastructure,Integration}/   shared base classes
  Shop.WebApi/                    host: Program.cs, appsettings.json
  Modules/Orders/
    src/
      Orders.Domain/              Entities/, Repositories/ (interfaces), Identifiers/
      Orders.Application/         Commands/<Name>/, Queries/<Name>/, Data/IQueryDb.cs
      Orders.Infrastructure/      OrdersModule.cs, Persistence/, IntegrationEventHandlers/
      Orders.Integration/         IntegrationEvents/, the only project other modules may reference
      Orders.Api/                 Endpoints/
    tests/Orders.Tests.{Unit,Integration,Architecture}/
tests/Shop.Tests.{Architecture,Integration,Common}/   for tests that cover several modules
openapi/                          one generated contract per module, committed
aspire/                           only with --aspire
web/                              only with --web or add-web
```

## Use the CLI to create files

The CLI puts files, namespaces and project references where the generators and architecture tests expect them. Scaffold first, then edit the result. Add `--dry-run` to preview.

| Task | Command |
|---|---|
| New solution | `modulus init Shop --aspire --transport rabbitmq` |
| New module | `modulus add-module Orders` |
| Aggregate with repository | `modulus add-entity Order --module Orders --aggregate --properties "CustomerId:Guid,Total:decimal"` |
| Command, handler, validator | `modulus add-command PlaceOrder --module Orders --result-type Guid` |
| Query and handler | `modulus add-query GetOrderById --module Orders --result-type OrderDto` |
| Endpoint | `modulus add-endpoint PlaceOrderEndpoint --module Orders --method POST --command PlaceOrder --result-type Guid` |
| Integration event | `modulus add-event OrderPlaced --module Orders --properties "OrderId:Guid,CustomerId:Guid,Total:decimal"` |
| Consumer in another module | `modulus add-consumer OrderPlaced --module Loyalty` |
| Migration | `modulus add-migration AddOrders --module Orders` |
| React frontend | `modulus add-web` |
| Check the solution | `modulus doctor` |

The [CLI reference](references/cli.md) lists every option and what each command leaves for you to do by hand.

## Rules

- **Handlers return `Result` or `Result<T>`.** Return `Error.NotFound(...)`, `Error.Conflict(...)` and so on for expected failures. Do not throw for them.
- **Do not call `SaveChangesAsync` in a command handler.** `UnitOfWorkBehavior` saves the module's context after the handler returns success, and saves nothing after a failure.
- **Outside a command, save yourself.** Integration event handlers and background services must call `SaveChangesAsync` on the module's context.
- **Modules reference each other only through `*.Integration` projects.** Analyzer MOD001 fails the build otherwise. Share data with events, not with another module's `DbContext` or repository.
- **Publish integration events with `IModuleOutbox<THandler>.Add`.** The event is stored in the same transaction as the business data. `IMessageBus.Publish` sends at once and can announce a change that is never saved. The 5.0.0 CLI's `add-event` hint names `IMessageBus`; ignore it.
- **Write event consumers so a second run is harmless.** Delivery is at least once. The inbox skips repeats, but a crash between the handler's commit and the inbox record runs the handler again.
- **Do not inject a `DbContext` into Application code.** Use repositories for writes and `IQueryDb` for reads.
- **Do not register handlers or validators by hand.** `AddModulusHandlers()` in the host finds every `public`, non-generic handler and validator in the referenced projects. Repositories and other services do need registering, in `<Module>Module.cs`.
- **Map endpoints relative to the module's group.** `"/"` in the Orders module is `/api/orders`.
- **Guard startup work.** `dotnet build` starts the host to write `openapi/*.json`. Put migrations, seeding and required-setting checks inside `if (!ModuleOpenApiExtensions.IsGeneratingDocuments)`.
- **Package versions go in `Directory.Packages.props`**, never in a `.csproj`.

## Adding a feature

1. Scaffold the entity, command or query, and endpoint.
2. Give the command its properties, then write the validator and handler.
3. Register new repositories in `<Module>Module.cs`.
4. Bind the request body or route values in the endpoint.
5. If the model changed, run `modulus add-migration <Name> --module <Module>` and read the generated migration.
6. Replace the generated tests. Most expect `NotImplementedException`. A command without a result type gets a handler that returns success and a test that passes, so check that you wrote it.
7. Run `dotnet build`, `dotnet test` and `modulus doctor`. Commit the changed files in `openapi/`.
8. With a frontend, run `npm run codegen` and `npm run verify` in `web/`.

Integration tests start SQL Server in Docker. Without Docker, run the unit and architecture projects on their own and say that you skipped the rest.

## References

Read the one that matches the task.

| File | Read it when you |
|---|---|
| [application](references/application.md) | write commands, queries, validators, endpoints, domain events, streams or pipeline behaviors |
| [persistence](references/persistence.md) | work on entities, typed IDs, repositories, `IQueryDb`, contexts or migrations |
| [messaging](references/messaging.md) | publish or consume events, turn messaging on, choose a broker, or handle failed messages |
| [testing](references/testing.md) | write unit, messaging, integration or architecture tests |
| [cli](references/cli.md) | need a command's options, or what it does not do |
| [frontend](references/frontend.md) | touch `openapi/` or `web/` |
| [upgrading](references/upgrading.md) | change ModulusKit or .NET versions, or work in a 4.x solution |
| [troubleshooting](references/troubleshooting.md) | hit a build error, a `MOD` or `MODGEN` diagnostic, or wrong behavior at runtime |

Full documentation: <https://adamwyatt34.github.io/Modulus/>
