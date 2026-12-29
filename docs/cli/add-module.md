# modulus add-module

Adds a new feature module to an existing Modulus solution. Each module is generated with a full five-layer architecture and three test projects, following clean architecture principles with enforced boundaries.

## Synopsis

```bash
modulus add-module <module-name> [options]
```

## Arguments

| Argument | Description |
|---|---|
| `<module-name>` | PascalCase name for the module (e.g., `Catalog`, `OrderManagement`). |

## Options

| Option | Description | Default |
|---|---|---|
| `--solution, -s <path>` | Path to the `.slnx` solution file. If omitted, the CLI auto-discovers the nearest solution by walking up the directory tree. | Auto-discovered |
| `--no-endpoints` | Skip generating the Api layer project. Useful for modules that only communicate via integration events and have no HTTP surface. | Api layer included |
| `--dry-run` | Print every file that would be created, the host `ProjectReference` edit, and the solution/restore steps that would run, without writing anything or running any process. | Disabled |
| `--no-restore` | Skip running `dotnet restore` after scaffolding. The module is still added to the `.slnx` via `dotnet sln add`. | Restore runs |

## Generated Output

Running `modulus add-module Catalog` inside an `EShop` solution generates the module under `src/Modules/Catalog/`, with source projects in `src/` and test projects in `tests/`. Project names are `{Module}.{Layer}`; namespaces are `{Solution}.{Module}.{Layer}` (e.g. `EShop.Catalog.Application`):

```
src/Modules/Catalog/
├── src/
│   ├── Catalog.Domain/
│   │   ├── Catalog.Domain.csproj
│   │   └── AssemblyReference.cs
│   ├── Catalog.Application/
│   │   ├── Catalog.Application.csproj
│   │   ├── Data/
│   │   │   └── IQueryDb.cs
│   │   └── Samples/
│   │       ├── GetSampleQuery.cs
│   │       └── GetSampleQueryHandler.cs
│   ├── Catalog.Infrastructure/
│   │   ├── Catalog.Infrastructure.csproj
│   │   ├── CatalogModule.cs            # IModuleRegistration — DI + endpoint wiring
│   │   └── Persistence/
│   │       ├── CatalogDbContext.cs
│   │       └── CatalogReadOnlyDbContext.cs
│   ├── Catalog.Api/
│   │   ├── Catalog.Api.csproj
│   │   └── Endpoints/
│   │       ├── CatalogEndpointRegistration.cs
│   │       └── GetSample.cs            # GET /api/catalog/sample
│   └── Catalog.Integration/
│       └── Catalog.Integration.csproj
└── tests/
    ├── Catalog.Tests.Unit/
    │   └── Catalog.Tests.Unit.csproj
    ├── Catalog.Tests.Integration/
    │   ├── Catalog.Tests.Integration.csproj
    │   ├── CatalogEndpointTests.cs
    │   └── CatalogIntegrationTestBase.cs
    └── Catalog.Tests.Architecture/
        ├── Catalog.Tests.Architecture.csproj
        └── LayerDependencyTests.cs
```

The module ships with a working sample slice -- `GetSampleQuery` in Application and the `GetSample` endpoint in Api -- so a fresh module responds at `GET /api/catalog/sample` as soon as the host runs.

### Layer Responsibilities

| Layer | Purpose |
|---|---|
| **Domain** | Entities, aggregate roots, value objects, domain events, repository interfaces |
| **Application** | Commands, queries, handlers, validators, DTOs, application contracts |
| **Infrastructure** | EF Core DbContext, repository implementations, external service integrations |
| **Api** | Minimal API endpoint definitions and module route registration |
| **Integration** | Integration events shared with other modules via the message bus |

### Automatic Updates

When you add a module, the CLI also:

1. **Updates the solution file** (`EShop.slnx`) -- All five source projects and three test projects are added to the solution with proper folder grouping (`/src/Modules/Catalog/` and `/tests/Modules/Catalog/`).
2. **Wires the host reference** -- A `ProjectReference` to `Catalog.Infrastructure` is added to `EShop.WebApi.csproj`, which is what makes the module visible to the module auto-discovery source generator.
3. **Runs `dotnet restore`** so the solution is immediately buildable.

At startup the module is then auto-discovered: the source generator scans the host's referenced assemblies for `IModuleRegistration` implementations and emits the `AddAllModules(...)` / `MapAllModuleEndpoints()` calls that `Program.cs` already makes. No manual composition root file needs to be updated.

### OpenAPI document

For Catalog, `services.AddModuleOpenApi("catalog")` registers a document and `WithGroupName("catalog")` assigns the module's routes to it. Build and commit `openapi/EShop.WebApi_catalog.json` with the module. A module created with `--no-endpoints` registers no document.

If the CLI cannot find `src/BuildingBlocks.Infrastructure/OpenApi/ModuleOpenApiExtensions.cs`, it prints a note and generates the module for a host with a single OpenAPI document.

### Messaging before 5.0.0

When `Directory.Packages.props` pins `ModulusKit.Messaging` below 5, the CLI omits the two
module registrations and prints the lines to add after `modulus upgrade`. Follow the
[upgrade sequence](/messaging/outbox-pattern#solutions-scaffolded-before-5-0-0) before deploying them.
A 5.0.0 prerelease includes these methods. For an MSBuild property, the CLI assumes the current API.

### Security pin for `System.Security.Cryptography.Pkcs`

If `Directory.Packages.props` contains neither a version for `System.Security.Cryptography.Pkcs` nor an import, the CLI creates the module without the pin and prints a note. To pin the version for GHSA-846f-f764-76mx and GHSA-2fmv-rv2c-59x7, add both entries.

In an `ItemGroup` in `Directory.Packages.props`, add

```xml
<PackageVersion Include="System.Security.Cryptography.Pkcs" Version="10.0.16" />
```

In an `ItemGroup` in the module's infrastructure project (for example, `Catalog.Infrastructure.csproj`), add

```xml
<PackageReference Include="System.Security.Cryptography.Pkcs" />
```

## Frontend

When `web/kubb.config.ts` exists, `modulus add-module Catalog` creates `web/src/modules/catalog/index.ts`, `queries/catalog.queries.ts` and `screens/CatalogHome.tsx` under that module, plus `web/src/routes/catalog/index.tsx`. A dry run lists the four `create` lines and three `next` lines.

1. Run `dotnet build` to write the contract.
2. Run `npm run codegen` in `web/` to generate the client and route tree. Until then the imports cannot typecheck.
3. Add a link to `/catalog` in `web/src/routes/__root.tsx`.

An existing module or route folder stops the command before any writes. With `--no-endpoints`, missing per-module contracts or an [ineligible name](/frontend/#names-and-endpoints), the CLI explains why it created only the backend.

## Examples

**Add a module with all five layers:**

```bash
modulus add-module Catalog
```

**Add a module without the Api layer (backend-only module):**

```bash
modulus add-module Notifications --no-endpoints
```

**Add a module to a specific solution:**

```bash
modulus add-module Billing --solution ./path/to/EShop.slnx
```

**Preview what would be created without writing anything:**

```bash
modulus add-module Billing --dry-run
```

**Add a module in a scripted/CI setup that restores separately:**

```bash
modulus add-module Billing --no-restore
```

## See Also

- [modulus init](./init) -- Create the solution first
- [modulus list-modules](./list-modules) -- See all modules in the solution
- [modulus add-entity](./add-entity) -- Add entities to your new module
- [Module Anatomy](/architecture/module-anatomy) -- Deep dive into the five-layer structure
