# Upgrading

- [Which version runs where](#which-version-runs-where)
- [Change the version](#change-the-version)
- [Fixes to copy into an older solution](#fixes-to-copy-into-an-older-solution)
- [From 4.x to 5.0](#from-4x-to-50)
- [Move to .NET 11](#move-to-net-11)
- [Working in a 4.x solution](#working-in-a-4x-solution)

## Which version runs where

| ModulusKit | .NET 8 | .NET 10 | .NET 11 |
|---|---|---|---|
| 5.0 | no | yes | yes |
| 4.3 | yes | yes | no native build |

.NET 8 projects stay on 4.3.0, which receives no more fixes. `modulus init` creates .NET 10 projects.

## Change the version

```powershell
dotnet tool update --global ModulusKit.Cli
modulus upgrade --dry-run
modulus upgrade
dotnet restore
dotnet build
modulus doctor
```

`modulus upgrade` changes only the `ModulusKit.*` versions in `Directory.Packages.props`. It does not touch code that an earlier version scaffolded. Read the [changelog](https://github.com/adamwyatt34/Modulus/blob/main/CHANGELOG.md) for each version in between.

## Fixes to copy into an older solution

Two fixes made after 5.0.0 are in scaffolded code, so upgrading the packages does not bring them. A solution needs them if `BuildingBlocks.Infrastructure/Persistence` has no `UtcDateTimeConverter.cs`.

**Dates are read back as UTC.** Check first that no `DateTime` column holds local times, because they would be reported as UTC. Add this class:

```csharp
// src/BuildingBlocks.Infrastructure/Persistence/UtcDateTimeConverter.cs
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Shop.BuildingBlocks.Infrastructure.Persistence;

public sealed class UtcDateTimeConverter() : ValueConverter<DateTime, DateTime>(
    value => value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value,
    value => DateTime.SpecifyKind(value, DateTimeKind.Utc));
```

Then add this to `BaseDbContext` and to every `<Module>ReadOnlyDbContext`. No migration is needed:

```csharp
protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
{
    base.ConfigureConventions(configurationBuilder);
    configurationBuilder.Properties<DateTime>().HaveConversion<UtcDateTimeConverter>();
}
```

**A malformed request returns 400 in Development.** Add this at the start of `TryHandleAsync` in the host's `Middleware/GlobalExceptionHandler.cs`, with `using Microsoft.AspNetCore.WebUtilities;`:

```csharp
if (exception is BadHttpRequestException badRequest)
{
    httpContext.Response.StatusCode = badRequest.StatusCode;
    await httpContext.Response.WriteAsJsonAsync(new ProblemDetails
    {
        Status = badRequest.StatusCode,
        Title = ReasonPhrases.GetReasonPhrase(badRequest.StatusCode),
        Detail = badRequest.Message,
    }, cancellationToken);

    return true;
}
```

## From 4.x to 5.0

The packages upgrade without code changes. After that, module outboxes and inboxes are a separate, optional step.

In a 4.x scaffold, each module has messaging tables that nothing reads. All messages go through one shared outbox and inbox registered in the host. Moving to one pair per module has consequences in production:

- Unsent rows already in a module's outbox table are sent as soon as the module is registered. Inspect them first.
- The history of handled events stays in the old shared table, so an event delivered again after the switch runs its handlers again.

Follow [the documented steps](https://adamwyatt34.github.io/Modulus/messaging/outbox-pattern#solutions-scaffolded-before-5-0-0) in order. They cover the mapping changes, the migration for each module, the SQL to inspect old rows, the edit to `BaseDbContext` and how to go back. Do not copy the `AddModulusOutbox<TContext>` line on its own. Confirm the plan with the team before you change a deployed system.

Once the packages are on 5.0, `modulus add-module` gives each new module its own outbox and inbox, and they work next to the shared ones. Check two things first:

- If the solution maps modules to one shared table with a schema in `ToTable`, delete the `AddModulusOutbox` line from the new module.
- `BaseDbContext` still needs the edit from the documented steps. Without it, events queued by a domain event handler are lost with no error.

## Move to .NET 11

1. Install the .NET 11 SDK and update `global.json` if there is one.
2. Change `TargetFramework` to `net11.0`. Look in `Directory.Build.props` first.
3. In `Directory.Packages.props`, raise every package on 10.0.x to its 11.0.x version. Check **every** EF Core package, including the database provider. A 10.x provider can restore next to EF Core 11 without an error, and `modulus doctor` does not check for it. `System.Security.Cryptography.Pkcs` must move too, or restore fails with NU1605.
4. Raise `Microsoft.OpenApi` to 3.11.0 or a later 3.x version.
5. In `BuildingBlocks.Application.csproj`, delete the references to `Microsoft.Extensions.DependencyInjection.Abstractions` and `Microsoft.Extensions.Logging.Abstractions`. .NET 11 includes both, and the build warns with NU1510 while they stay.
6. Update `dotnet-ef`, the Dockerfile's base images and the CI workflow.
7. Build and run all tests, including the integration tests.

## Working in a 4.x solution

These differ from the rest of this skill:

- `IModuleOutbox<T>` does not exist. Publishers inject `IOutboxStore` and call `await outbox.Save(@event, cancellationToken)`. That call saves at once in the shared table, separately from the business data.
- The host registers the shared tables with `AddModulusOutbox(o => ...)` and `AddModulusInbox(o => ...)`, and creates them with `UseModulusMessagingMigrationsAsync()`.
- Solutions created before 4.1 may register `IUnitOfWork` with a plain `AddScoped` in every module. Then only the last module registered is saved. Replace it with `services.AddModuleUnitOfWork<OrdersDbContext>(...)`, as current scaffolds do.
