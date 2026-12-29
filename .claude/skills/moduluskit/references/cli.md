# The modulus CLI

- [Install](#install)
- [Create](#create)
- [Inspect and maintain](#inspect-and-maintain)
- [Operate](#operate)
- [What the CLI leaves to you](#what-the-cli-leaves-to-you)

Run commands from anywhere inside the solution. Most accept `--solution <path>` to point at another one. Names are PascalCase. Every command that writes files has `--dry-run`, except `remove-module`, which previews unless you pass `--confirm`. `modulus <command> --help` is always current.

## Install

```powershell
dotnet tool install --global ModulusKit.Cli
dotnet tool update --global ModulusKit.Cli
modulus version
```

## Create

| Command | Options |
|---|---|
| `init <Solution>` | `--output <dir>`, `--aspire`, `--web`, `--transport inmemory\|rabbitmq\|azureservicebus`, `--ci github`, `--dockerfile`, `--no-git`, `--no-restore`, `--modulus-kit-version <version>` |
| `add-module <Module>` | `--no-endpoints` leaves out the Api project, `--no-restore` |
| `add-entity <Entity>` | `--module`, `--aggregate`, `--id-type guid\|int\|long\|string\|<TypedId>`, `--properties "Name:string,Total:decimal"` |
| `add-command <Command>` | `--module`, `--result-type <T>`. Without a result type the handler returns `Result` |
| `add-query <Query>` | `--module`, `--result-type <T>` (required) |
| `add-endpoint <Endpoint>` | `--module`, `--method GET\|POST\|PUT\|DELETE`, `--route "/{id:guid}"`, `--command <Name>` or `--query <Name>`, `--result-type <T>` |
| `add-event <Event>` | `--module` (the owner), `--properties "OrderId:Guid"` |
| `add-consumer <Event>` | `--module` (the consumer), `--event-module <Module>` when two modules declare the same event name |
| `add-migration <Name>` | `--module`, `--context <DbContext>`, `--output-dir <dir>` |
| `add-web` | `--no-restore`. See [frontend](frontend.md) |

`add-entity` creates a repository with or without `--aggregate`. An entity that belongs to an aggregate is loaded and saved through it, so delete the repository it gets.

The CLI adds `using` directives for its own files only. With `--result-type "PagedResult<OrderSummary>"`, add `using Shop.BuildingBlocks.Application.Pagination;` to the query, the handler and the endpoint.

Route values are passed to the command or query by position. `--route "/{id:guid}" --query GetOrderById` writes `new GetOrderById(id)`, which compiles once the record has a matching `Guid` parameter.

## Inspect and maintain

| Command | Use |
|---|---|
| `list-modules`, `list-entities`, `list-events`, `list-consumers` | See what exists. `--json` for scripts |
| `doctor` | Checks the solution's structure, package versions, unit of work, messaging settings, project references and migrations. `--json`. Exit code 1 on failure. With `--strict`, 2 when there are only warnings |
| `upgrade` | Changes every `ModulusKit.*` version to the CLI's own, or to `--version`. See [upgrading](upgrading.md) |
| `remove-module <Module>` | Prints a preview. `--confirm` deletes the module's code. `--force` ignores references from other modules. The database keeps the module's tables |

There is no command to rename a module, entity or command. The [rename checklist](https://adamwyatt34.github.io/Modulus/cli/rename-module) lists the manual steps for a module.

## Operate

`outbox`, `inbox` and `dlq` work on a running system's database or broker. [Failed messages](messaging.md#failed-messages) shows the common ones.

```powershell
modulus outbox purge-processed --schema orders --older-than-days 30
modulus inbox purge --schema orders --older-than-days 30
```

Both print a count and delete nothing until you add `--confirm`. They support `--provider SqlServer` (the default) and `Sqlite`.

## What the CLI leaves to you

| After | Do this |
|---|---|
| `add-entity` | Register the repository in `<Module>Module.cs`. Set lengths and precision. With the 5.0.0 CLI, remove `IsRequired()` from nullable properties. Expose the entity on `IQueryDb` if queries need it. Create a migration |
| `add-command` | Give the record its properties, then write the validator, handler and test. Without `--result-type` the generated handler returns success and its test passes, so it looks finished when it is not |
| `add-query` | Create the result type. Give the record its parameters, then write the handler and test |
| `add-endpoint` | Bind the request body. Shorten the name in `WithName`, which the CLI copies from the class (`PlaceOrderEndpoint`), because it also names the frontend hook. Add `Produces` and `ProducesProblem` for each response |
| `add-event` | Queue it with `IModuleOutbox<T>`. The 5.0.0 CLI's hint names `IMessageBus.Publish`, which skips the outbox |
| `add-consumer` | Write the handler. Add the module's Infrastructure assembly to `options.Assemblies` if this is its first consumer |
| `add-module` | Add a navigation link if there is a frontend. The host finds the module by itself |
| `add-migration` | Read the migration and apply it |
