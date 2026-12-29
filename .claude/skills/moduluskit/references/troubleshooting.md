# Troubleshooting

- [First steps](#first-steps)
- [Build errors](#build-errors)
- [Analyzer rules](#analyzer-rules)
- [Generator diagnostics](#generator-diagnostics)
- [Data](#data)
- [Events](#events)
- [Startup](#startup)

## First steps

Run `modulus doctor` and `dotnet build`, and read the first error, not the last. For a runtime problem, find the module's schema and look at its `OutboxMessages`, `InboxMessages` and `InboxMessageConsumers` tables.

## Build errors

| Symptom | Cause and fix |
|---|---|
| `CS0234`: `EntityFrameworkCore` does not exist, in an Application project | Reference `Microsoft.EntityFrameworkCore` there. See [the read side](persistence.md#the-read-side) |
| `CS7036` in a new endpoint | The command or query has properties that the generated `new PlaceOrder()` does not pass. Bind it from the request |
| `CS0246` for a DTO after `add-query` | The CLI does not create the result type. Write it |
| The build fails while writing `openapi/*.json` | The host threw during startup. Guard the new startup code with `ModuleOpenApiExtensions.IsGeneratingDocuments` |
| `AddModulusHandlers`, `AddAllModules` or `MapAllModuleEndpoints` is missing | They are generated in the host's root namespace. Check `using Shop.WebApi;`, and that the host references `ModulusKit.Generators` and the module's projects |
| `ConnectionString is required for RabbitMQ transport` during `add-migration` | ModulusKit 5.0.0 or earlier. Upgrade, or add `EF.IsDesignTime` to the transport check as in [Turn messaging on](messaging.md#turn-messaging-on) |

`add-migration` hides the real `dotnet ef` error. Run the command it prints to see it.

## Analyzer rules

| ID | Default | Meaning | Fix |
|---|---|---|---|
| MOD001 | error | A module uses another module's internals | Reference only its `Integration` project and exchange events |
| MOD002 | warning | A handler does not return `Result` or `Result<T>` | Change the return type |
| MOD003 | warning | A handler throws for an expected failure | Return an `Error`. Has a code fix |
| MOD004 | warning | Infrastructure types or attributes in a Domain project | Move the mapping to Infrastructure. Has a code fix |
| MOD005 | info | An entity has a public setter | Make it private and add a method. Has a code fix |

A team can change severities in `.editorconfig` with `dotnet_diagnostic.MOD002.severity = error`. Fix the code instead of suppressing the rule.

## Generator diagnostics

| ID | Default | Meaning |
|---|---|---|
| MODGEN001 | error | A `[StronglyTypedId]` type is not `partial` |
| MODGEN002 | error | It is not a `record struct` |
| MODGEN003 | info | An open generic handler was skipped. Register it by hand |
| MODGEN004 | warning | A type implements only part of `IModuleRegistration`, so the module was skipped |
| MODGEN005 | error | The ID's backing type is not `Guid`, `int`, `long` or `string` |
| MODGEN006 | error | The ID type is nested inside another type |

If a handler is not found at runtime, check that it is `public`, not generic, and in a project the host references.

## Data

| Symptom | Cause and fix |
|---|---|
| A command succeeds but nothing is stored | The handler returned a failure, or changed an entity it read through `IQueryDb`, which tracks nothing. Otherwise the module lacks `AddModuleUnitOfWork<TContext>` for the command's assembly |
| Changes made in an integration event handler vanish | Nothing saves for you there. Call `SaveChangesAsync` |
| `Unable to resolve service for type 'IUnitOfWork'` | It is registered per module under a key. Inject the module's `DbContext` in Infrastructure instead |
| `Unable to resolve service` for a repository | Register it in `<Module>Module.cs` |
| `Invalid object name 'orders.OutboxMessages'` | The module's migration was not created or not applied |
| `The provider for the source 'IQueryable' doesn't implement 'IAsyncQueryProvider'` | A unit test passes a list to an asynchronous query. See [testing](testing.md#handlers) |

## Events

Follow the event from the publisher to the handler:

| Where it stops | Check |
|---|---|
| No row in the publisher's `OutboxMessages` | The command failed, or code outside a command did not save |
| `Register the assembly of ... with AddModulusOutbox<TContext>` | The publishing class is in an assembly the module did not list in `AddModulusOutbox<TContext>` |
| The row stays with `ProcessedAt` empty and `Attempts` at 0 | Messaging is off in `Program.cs`, or the row is scheduled for later |
| `Attempts` is rising and `LastError` is filled | The broker refused the message or could not be reached |
| The row is processed but no handler runs | The consumer module's Infrastructure assembly is missing from `options.Assemblies`, or the consumer runs in an app with a different `EndpointName` |
| The log says `unknown or disallowed type` | The host does not know the event's type. Add the event's `Integration` assembly to `options.Assemblies` |
| The handler ran and the message is in the dead-letter queue | It threw on every attempt. Fix it, deploy, then [replay](messaging.md#failed-messages) |
| A handler runs twice for each event | Its module has no `AddModulusInbox<TContext>`, and the solution is on ModulusKit 5.0.0 or earlier. There, a host that calls both `AddModulusHandlers()` and `AddModulusMessaging` runs each handler twice unless an inbox stops it. Add the inbox, which a redelivered event needs anyway |

## Startup

| Symptom | Cause and fix |
|---|---|
| Dates come back from the API without a `Z` | The solution was created by 5.0.0 or earlier. [Copy the fix](upgrading.md#fixes-to-copy-into-an-older-solution) |
| The host names a missing transport package | Reference the broker package and call its `Add...Transport()` method |
| `Outbox assemblies overlap` or `Inbox assemblies overlap` | Two modules list the same assembly. Each assembly belongs to one module |
| A malformed request returns 500 in Development and 400 elsewhere | The solution was created by 5.0.0 or earlier. In Development, ASP.NET Core throws for a value it cannot bind, and that version's `GlobalExceptionHandler` turns every exception into a 500. [Copy the fix](upgrading.md#fixes-to-copy-into-an-older-solution) |
| `/readyz` reports unhealthy | A messaging check failed. Its description names the broker problem, or the outbox that is behind or unreachable |
| Every request to a protected group fails after `RequireAuthorization()` | No authentication scheme is registered in `Program.cs` |
